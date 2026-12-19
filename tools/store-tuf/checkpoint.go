package main

import (
	"bytes"
	"context"
	"crypto/rand"
	"crypto/sha256"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"reflect"

	"github.com/theupdateframework/go-tuf/v2/metadata"
	"github.com/theupdateframework/go-tuf/v2/metadata/trustedmetadata"
)

type checkpointStore struct {
	root                     *os.Root
	lock                     *os.File
	bootstrap                []byte
	initialRoot, highestRoot int64
	terminal                 error
}

func openCheckpointStore(state, fingerprint string, bootstrap []byte, rootVersion int64) (*checkpointStore, error) {
	state, err := filepath.Abs(state)
	if err != nil {
		return nil, err
	}
	if err := os.Mkdir(state, 0700); err != nil && !errors.Is(err, os.ErrExist) {
		return nil, err
	}
	base, err := openStateRoot(state)
	if err != nil {
		return nil, err
	}
	defer base.Close()
	if err := base.Mkdir(fingerprint, 0700); err != nil && !errors.Is(err, os.ErrExist) {
		return nil, err
	}
	info, err := base.Lstat(fingerprint)
	if err != nil {
		return nil, err
	}
	if !info.IsDir() {
		return nil, errors.New("bootstrap state is not a regular directory")
	}
	root, err := base.OpenRoot(fingerprint)
	if err != nil {
		return nil, err
	}
	lock, err := openStateLock(root)
	if err != nil {
		root.Close()
		return nil, err
	}
	return &checkpointStore{root: root, lock: lock, bootstrap: bootstrap, initialRoot: rootVersion}, nil
}

func openStateRoot(path string) (*os.Root, error) {
	info, err := os.Lstat(path)
	if err != nil {
		return nil, err
	}
	if !info.IsDir() {
		return nil, errors.New("state must be a regular directory")
	}
	return os.OpenRoot(path)
}

func openStateLock(root *os.Root) (*os.File, error) {
	const name = ".lock"
	info, err := root.Lstat(name)
	if err == nil && !info.Mode().IsRegular() {
		return nil, errors.New("invalid checkpoint lock file")
	}
	if err != nil && !errors.Is(err, os.ErrNotExist) {
		return nil, err
	}
	file, err := root.OpenFile(name, os.O_CREATE|os.O_RDWR, 0600)
	if err != nil {
		return nil, err
	}
	if err := lockFile(file); err != nil {
		file.Close()
		return nil, fmt.Errorf("cannot acquire checkpoint lock: %w", err)
	}
	return file, nil
}

func (s *checkpointStore) close() {
	s.lock.Close()
	s.root.Close()
}

func (s *checkpointStore) Load(ctx context.Context, role string) (data []byte, err error) {
	defer func() {
		if err != nil && !errors.Is(err, os.ErrNotExist) && !errors.Is(err, context.Canceled) &&
			!errors.Is(err, context.DeadlineExceeded) {
			s.terminal = err
		}
	}()
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	switch role {
	case metadata.ROOT:
		return s.loadRootChain()
	case metadata.TIMESTAMP, metadata.SNAPSHOT, metadata.TARGETS:
		return s.read(role+".json", maxCatalog)
	default:
		return nil, errors.New("unexpected checkpoint role")
	}
}

func (s *checkpointStore) Persist(ctx context.Context, role string, data []byte) (err error) {
	defer func() {
		if err != nil {
			s.terminal = err
		}
	}()
	if err := ctx.Err(); err != nil {
		return err
	}
	switch role {
	case metadata.ROOT:
		root, err := markedRoot(data)
		if err != nil {
			return err
		}
		version := root.Signed.Version
		if version != s.highestRoot+1 || version > s.initialRoot+maxRotations {
			return errors.New("root chain is outside the bounded test policy")
		}
		if err := s.replace(rootFile(version), data); err != nil {
			return err
		}
		s.highestRoot = version
		return nil
	case metadata.TIMESTAMP, metadata.SNAPSHOT, metadata.TARGETS:
		return s.replace(role+".json", data)
	default:
		return errors.New("unexpected checkpoint role")
	}
}

func (s *checkpointStore) loadRootChain() ([]byte, error) {
	trusted, err := trustedmetadata.New(s.bootstrap)
	if err != nil {
		return nil, err
	}
	latest := s.bootstrap
	s.highestRoot = s.initialRoot
	missing := false
	for version := s.initialRoot + 1; version <= s.initialRoot+maxRotations; version++ {
		data, err := s.read(rootFile(version), maxRoot)
		if errors.Is(err, os.ErrNotExist) {
			missing = true
			continue
		}
		if err != nil {
			return nil, err
		}
		if missing {
			return nil, errors.New("cached root chain has a missing version")
		}
		if _, err := markedRoot(data); err != nil {
			return nil, err
		}
		if _, err := trusted.UpdateRoot(data); err != nil {
			return nil, err
		}
		s.highestRoot = version
		latest = data
	}
	return latest, nil
}

func rootFile(version int64) string { return fmt.Sprintf("%d.root.json", version) }

func (s *checkpointStore) read(name string, limit int64) ([]byte, error) {
	info, err := s.root.Lstat(name)
	if err != nil {
		return nil, err
	}
	if !info.Mode().IsRegular() || info.Size() > limit {
		return nil, errors.New("invalid checkpoint file")
	}
	file, err := s.root.Open(name)
	if err != nil {
		return nil, err
	}
	defer file.Close()
	return readBounded(file, limit)
}

func (s *checkpointStore) replace(name string, data []byte) error {
	temp := ".checkpoint-" + rand.Text()
	file, err := s.root.OpenFile(temp, os.O_CREATE|os.O_WRONLY|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	defer s.root.Remove(temp)
	_, writeErr := file.Write(data)
	if err := errors.Join(writeErr, file.Sync(), file.Close()); err != nil {
		return err
	}
	return s.root.Rename(temp, name)
}

func (s *checkpointStore) verifyCatalogLinks(ctx context.Context, trusted trustedmetadata.TrustedMetadata) error {
	if trusted.Timestamp == nil || trusted.Snapshot == nil || trusted.Targets[metadata.TARGETS] == nil {
		return errors.New("catalog requires all top-level TUF metadata")
	}
	// The updater can accept a previously verified snapshot from cache based on
	// its version. Bind the exact cached envelope to each accepted parent link.
	if err := verifyMetadataLink(ctx, s, metadata.TIMESTAMP, metadata.SNAPSHOT,
		trusted.Timestamp.Signed.Meta["snapshot.json"], trusted.Snapshot, metadata.Snapshot()); err != nil {
		return err
	}
	return verifyMetadataLink(ctx, s, metadata.SNAPSHOT, metadata.TARGETS,
		trusted.Snapshot.Signed.Meta["targets.json"], trusted.Targets[metadata.TARGETS], metadata.Targets())
}

func verifyMetadataLink[T metadata.Roles](ctx context.Context, s *checkpointStore, parentRole, role string,
	link *metadata.MetaFiles, trusted, scratch *metadata.Metadata[T]) error {
	description := parentRole + " to " + role + ".json"
	if link == nil || link.Length <= 0 || len(link.Hashes["sha256"]) != sha256.Size {
		return fmt.Errorf("%s requires a positive length and SHA-256", description)
	}
	data, err := s.Load(ctx, role)
	if err != nil {
		return fmt.Errorf("%s: %w", description, err)
	}
	if err := link.VerifyLengthHashes(data); err != nil {
		return fmt.Errorf("%s: %w", description, err)
	}
	parsed, err := scratch.FromBytes(data)
	if err != nil || !reflect.DeepEqual(parsed, trusted) {
		return fmt.Errorf("%s: cached bytes differ from the accepted metadata", description)
	}
	return nil
}

func retainIntermediates(ctx context.Context, s *checkpointStore, f *boundedFetcher, trusted trustedmetadata.TrustedMetadata) error {
	if err := retainMatching(ctx, s, metadata.TIMESTAMP, f.observed[metadata.TIMESTAMP], trusted.Timestamp, metadata.Timestamp()); err != nil {
		return err
	}
	return retainMatching(ctx, s, metadata.SNAPSHOT, f.observed[metadata.SNAPSHOT], trusted.Snapshot, metadata.Snapshot())
}

func retainMatching[T metadata.Roles](ctx context.Context, s *checkpointStore, role string, data []byte, trusted, scratch *metadata.Metadata[T]) error {
	if trusted == nil || len(data) == 0 {
		return nil
	}
	parsed, err := scratch.FromBytes(data)
	if err != nil || !reflect.DeepEqual(parsed, trusted) {
		return nil
	}
	previous, err := s.Load(ctx, role)
	if err != nil && !errors.Is(err, os.ErrNotExist) {
		return err
	}
	if bytes.Equal(previous, data) {
		return nil
	}
	return s.Persist(ctx, role, data)
}
