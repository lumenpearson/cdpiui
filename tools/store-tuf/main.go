// store-tuf fetches one catalog for the installed application's explicit test lane.
package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"os/signal"
	"path"
	"path/filepath"
	"strings"
	"time"

	"github.com/theupdateframework/go-tuf/v2/metadata"
	"github.com/theupdateframework/go-tuf/v2/metadata/config"
	"github.com/theupdateframework/go-tuf/v2/metadata/updater"
)

const (
	catalogName  = "catalog-v2.json"
	maxCatalog   = 4 << 20
	maxRoot      = 512000
	maxRotations = 32
	roleTimeout  = 20 * time.Second
)

type options struct {
	primary, mirror, bootstrap, bootstrapSHA256, state, output string
}

type resultReceipt struct {
	Origin        string    `json:"origin"`
	CatalogSHA256 string    `json:"catalogSha256"`
	ExpiresUTC    time.Time `json:"expiresUtc"`
}

type verifiedCatalog struct {
	data       []byte
	expiresUTC time.Time
}

var errCatalogExpired = errors.New("catalog metadata expired before output")

func main() {
	var opt options
	flags := flag.NewFlagSet("store-tuf", flag.ContinueOnError)
	flags.StringVar(&opt.primary, "primary", "", "required HTTPS TUF base directory")
	flags.StringVar(&opt.mirror, "mirror", "", "optional distinct HTTPS TUF base directory")
	flags.StringVar(&opt.bootstrap, "bootstrap", "", "required local test bootstrap root")
	flags.StringVar(&opt.bootstrapSHA256, "bootstrap-sha256", "", "required independent SHA-256 pin")
	flags.StringVar(&opt.state, "state", "", "required user-owned trust state directory")
	flags.StringVar(&opt.output, "output", "", "required fresh verified catalog path")
	if err := flags.Parse(os.Args[1:]); err != nil {
		if errors.Is(err, flag.ErrHelp) {
			return
		}
		os.Exit(2)
	}
	if flags.NArg() != 0 {
		fmt.Fprintln(os.Stderr, "store-tuf: positional operands are unsupported")
		os.Exit(2)
	}
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt)
	defer stop()
	if err := run(ctx, opt, newHTTPClient(), os.Stdout); err != nil {
		fmt.Fprintf(os.Stderr, "store-tuf: %v\n", err)
		os.Exit(1)
	}
}

func httpsBase(raw string) (*url.URL, error) {
	u, err := url.Parse(raw)
	if err != nil || u.Scheme != "https" || u.Hostname() == "" || u.User != nil ||
		u.Fragment != "" || u.RawQuery != "" || u.ForceQuery || u.RawPath != "" ||
		strings.Contains(u.Path, "\\") || strings.Contains(raw, "#") {
		return nil, errors.New("expected an HTTPS base directory without credentials, query or fragment")
	}
	cleanPath := path.Clean("/" + strings.TrimPrefix(u.Path, "/"))
	if u.Path != "" && strings.TrimSuffix(u.Path, "/") != strings.TrimSuffix(cleanPath, "/") {
		return nil, errors.New("expected a normalized HTTPS base directory")
	}
	u.Host = strings.ToLower(u.Host)
	if u.Port() == "443" {
		u.Host = strings.TrimSuffix(u.Host, ":443")
	}
	u.Path = strings.TrimSuffix(cleanPath, "/") + "/"
	return u, nil
}

func markedRoot(data []byte) (*metadata.Metadata[metadata.RootType], error) {
	root, err := metadata.Root().FromBytes(data)
	if err != nil {
		return nil, fmt.Errorf("invalid TUF root: %w", err)
	}
	if marker, ok := root.Signed.UnrecognizedFields["cdpiuiTestOnly"].(bool); !ok || !marker {
		return nil, errors.New("root must have a signed cdpiuiTestOnly marker")
	}
	if !root.Signed.ConsistentSnapshot || root.Signed.Version < 1 || root.Signed.Version > (1<<62) {
		return nil, errors.New("test root must use consistent snapshots and a supported root version")
	}
	return root, nil
}

func run(ctx context.Context, opt options, client *http.Client, stdout io.Writer) error {
	if opt.bootstrap == "" || opt.state == "" || opt.output == "" {
		return errors.New("--bootstrap, --state and --output are required")
	}
	primary, err := httpsBase(opt.primary)
	if err != nil {
		return fmt.Errorf("primary: %w", err)
	}
	origins := []*url.URL{primary}
	if opt.mirror != "" {
		mirror, err := httpsBase(opt.mirror)
		if err != nil {
			return fmt.Errorf("mirror: %w", err)
		}
		if mirror.String() == primary.String() {
			return errors.New("mirror must differ from primary")
		}
		origins = append(origins, mirror)
	}
	if _, err := os.Lstat(opt.output); err == nil {
		return errors.New("output already exists")
	} else if !errors.Is(err, os.ErrNotExist) {
		return err
	}
	if err := ctx.Err(); err != nil {
		return err
	}
	bootstrap, err := readRegularFile(opt.bootstrap, maxRoot)
	if err != nil {
		return fmt.Errorf("bootstrap: %w", err)
	}
	bootstrapHash := hashHex(bootstrap)
	if !strings.EqualFold(opt.bootstrapSHA256, bootstrapHash) {
		return errors.New("bootstrap SHA-256 pin differs")
	}
	root, err := markedRoot(bootstrap)
	if err != nil {
		return err
	}
	store, err := openCheckpointStore(opt.state, bootstrapHash, bootstrap, root.Signed.Version)
	if err != nil {
		return err
	}
	defer store.close()

	// Use one verified checkpoint directory for both origins and all restarts.
	noRedirect := *client
	noRedirect.CheckRedirect = func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }
	var failures []error
	for _, origin := range origins {
		if err := ctx.Err(); err != nil {
			return errors.Join(append(failures, err)...)
		}
		attempt, cancel := context.WithTimeout(ctx, roleTimeout)
		catalog, err := acquireCatalog(attempt, &noRedirect, origin, store)
		cancel()
		if err != nil {
			failures = append(failures, fmt.Errorf("%s: %w", origin, err))
			if store.terminal != nil {
				break
			}
			continue
		}
		if err := ctx.Err(); err != nil {
			return err
		}
		receipt := resultReceipt{
			Origin: origin.String(), CatalogSHA256: hashHex(catalog.data), ExpiresUTC: catalog.expiresUTC,
		}
		encodedReceipt, err := json.Marshal(receipt)
		if err != nil {
			return err
		}
		if err := writeFreshOutput(opt.output, catalog); err != nil {
			return err
		}
		_, err = stdout.Write(append(encodedReceipt, '\n'))
		return err
	}
	return errors.Join(failures...)
}

func acquireCatalog(ctx context.Context, client *http.Client, origin *url.URL, store *checkpointStore) (verifiedCatalog, error) {
	config, err := config.New(origin.JoinPath("metadata").String(), store.bootstrap)
	if err != nil {
		return verifiedCatalog{}, err
	}
	transport := &boundedFetcher{client: client, origin: origin, observed: make(map[string][]byte)}
	config.Fetcher = transport
	config.MetadataStore = store
	config.RemoteTargetsURL = origin.JoinPath("targets").String()
	config.MaxRootRotations = maxRotations + 1
	up, err := updater.NewContext(ctx, config)
	if err != nil {
		return verifiedCatalog{}, err
	}
	if err := up.RefreshContext(ctx); err != nil {
		if store.terminal != nil {
			return verifiedCatalog{}, err
		}
		// go-tuf can authenticate an intermediate checkpoint before final expiry checks.
		// Retain those authenticated bytes as the rollback floor across this failed attempt.
		known := up.GetTrustedMetadataSet()
		persist := retainIntermediates(context.WithoutCancel(ctx), store, transport, known)
		return verifiedCatalog{}, errors.Join(err, persist)
	}
	trusted := up.GetTrustedMetadataSet()
	if err := store.verifyCatalogLinks(ctx, trusted); err != nil {
		return verifiedCatalog{}, err
	}
	target := up.GetTopLevelTargets()[catalogName]
	if target == nil || target.Length <= 0 || target.Length > maxCatalog || len(target.Hashes["sha256"]) != sha256.Size {
		return verifiedCatalog{}, errors.New("catalog requires a bounded top-level target and SHA-256")
	}
	// The updater verifies and returns these bytes. Discard its separate target
	// cache write so only the caller's fresh output path can receive the catalog.
	_, data, err := up.DownloadTargetContext(ctx, target, os.DevNull, "")
	if err != nil {
		return verifiedCatalog{}, err
	}
	if err := checkCatalog(data); err != nil {
		return verifiedCatalog{}, err
	}
	// Round the signed deadline down to the whole-second precision of the receipt.
	expires := trusted.Root.Signed.Expires
	for _, candidate := range []time.Time{
		trusted.Timestamp.Signed.Expires, trusted.Snapshot.Signed.Expires, trusted.Targets[metadata.TARGETS].Signed.Expires,
	} {
		if candidate.Before(expires) {
			expires = candidate
		}
	}
	expires = expires.UTC().Truncate(time.Second)
	if !expires.After(time.Now()) {
		return verifiedCatalog{}, errCatalogExpired
	}
	return verifiedCatalog{data: data, expiresUTC: expires}, nil
}

func checkCatalog(data []byte) error {
	decoder := json.NewDecoder(bytes.NewReader(data))
	start, err := decoder.Token()
	if err != nil || start != json.Delim('{') {
		return errors.New("expected a JSON catalog object")
	}
	fields := make(map[string]json.RawMessage)
	for decoder.More() {
		key, err := decoder.Token()
		name, ok := key.(string)
		if err != nil || !ok {
			return errors.New("invalid catalog field")
		}
		if _, present := fields[name]; present {
			return errors.New("duplicate catalog field")
		}
		var value json.RawMessage
		if err := decoder.Decode(&value); err != nil {
			return errors.New("invalid catalog value")
		}
		fields[name] = value
	}
	if token, err := decoder.Token(); err != nil || token != json.Delim('}') {
		return errors.New("invalid catalog object ending")
	}
	if _, err := decoder.Token(); err != io.EOF {
		return errors.New("unexpected trailing catalog content")
	}
	var schema int
	var channel string
	if json.Unmarshal(fields["schemaVersion"], &schema) != nil ||
		json.Unmarshal(fields["channel"], &channel) != nil || schema != 2 || (channel != "test" && channel != "stable") {
		return errors.New("expected a schema version 2 test catalog or stable-formatted test selection")
	}
	return nil
}

func hashHex(data []byte) string {
	digest := sha256.Sum256(data)
	return hex.EncodeToString(digest[:])
}

func readRegularFile(name string, limit int64) ([]byte, error) {
	info, err := os.Lstat(name)
	if err != nil {
		return nil, err
	}
	if !info.Mode().IsRegular() || info.Size() > limit {
		return nil, errors.New("expected a bounded regular file")
	}
	file, err := os.Open(name)
	if err != nil {
		return nil, err
	}
	defer file.Close()
	return readBounded(file, limit)
}

func writeFreshOutput(name string, catalog verifiedCatalog) error {
	parent, err := os.OpenRoot(filepath.Dir(name))
	if err != nil {
		return err
	}
	defer parent.Close()
	name = filepath.Base(name)
	if !catalog.expiresUTC.After(time.Now()) {
		return errCatalogExpired
	}
	output, err := parent.OpenFile(name, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	_, writeErr := output.Write(catalog.data)
	err = errors.Join(writeErr, output.Sync(), output.Close())
	if err == nil && !catalog.expiresUTC.After(time.Now()) {
		err = errCatalogExpired
	}
	if err != nil {
		return errors.Join(err, parent.Remove(name))
	}
	return nil
}
