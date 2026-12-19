package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

type testFixture struct {
	Bootstrap                           []byte
	V1, V2, V2Expired                   map[string][]byte
	Successor, Unmarked, WrongSuccessor []byte
	Catalog                             []byte
	Incomplete                          map[string]map[string][]byte
	SameVersionSnapshot                 map[string][]byte
}

func fixture(t *testing.T) testFixture {
	t.Helper()
	return loadFixture(t, "fixture.json")
}

func loadFixture(t *testing.T, name string) testFixture {
	t.Helper()
	data, err := os.ReadFile(filepath.Join("testdata", name))
	if err != nil {
		t.Fatal(err)
	}
	var f testFixture
	if err := json.Unmarshal(data, &f); err != nil {
		t.Fatal(err)
	}
	return f
}

func TestRequiresPositiveLengthAndSHA256ForBothMetadataLinks(t *testing.T) {
	f := loadFixture(t, "metadata-links.json")
	for name, link := range map[string]string{
		"snapshot-length": "timestamp to snapshot.json", "snapshot-sha256": "timestamp to snapshot.json",
		"targets-length": "snapshot to targets.json", "targets-sha256": "snapshot to targets.json",
	} {
		t.Run(name, func(t *testing.T) {
			opt := localOptions(t, f)
			server := httptest.NewTLSServer(serveFiles(f.Incomplete[name]))
			defer server.Close()
			opt.primary = server.URL
			var stdout bytes.Buffer
			err := run(context.Background(), opt, server.Client(), &stdout)
			if err == nil || !strings.Contains(err.Error(), link) {
				t.Fatalf("expected incomplete %s link to fail verification, got %v", link, err)
			}
			if _, err := os.Stat(opt.output); !os.IsNotExist(err) || stdout.Len() != 0 {
				t.Fatal("incomplete metadata link produced a catalog or receipt")
			}
		})
	}
}

func TestVerifiedSnapshotCacheMustMatchExactBytesBoundByNewTimestamp(t *testing.T) {
	f := loadFixture(t, "metadata-links.json")
	opt := localOptions(t, f)
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if strings.HasPrefix(r.URL.Path, "/inconsistent/") {
			r.URL.Path = strings.TrimPrefix(r.URL.Path, "/inconsistent")
			serveFiles(f.SameVersionSnapshot).ServeHTTP(w, r)
			return
		}
		serveFiles(f.V1).ServeHTTP(w, r)
	}))
	defer server.Close()
	oldSnapshot := f.V1["/metadata/1.snapshot.json"]
	newSnapshot := f.SameVersionSnapshot["/metadata/1.snapshot.json"]
	if len(oldSnapshot) != len(newSnapshot) || bytes.Equal(oldSnapshot, newSnapshot) {
		t.Fatal("fixture must change the bytes without changing the snapshot size")
	}
	opt.primary = server.URL
	if err := run(context.Background(), opt, server.Client(), &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}
	accepted := opt.output
	opt.output = filepath.Join(filepath.Dir(accepted), "candidate.json")
	opt.primary, opt.mirror = server.URL+"/inconsistent/", server.URL
	var stdout bytes.Buffer
	if err := run(context.Background(), opt, server.Client(), &stdout); err == nil ||
		!strings.Contains(err.Error(), "timestamp to snapshot.json") || !strings.Contains(err.Error(), "new timestamp version 1 must be >= 2") {
		t.Fatalf("expected cached snapshot failure and rollback refusal on the mirror, got %v", err)
	}
	if _, err := os.Stat(opt.output); !os.IsNotExist(err) || stdout.Len() != 0 {
		t.Fatal("inconsistent metadata produced a catalog or receipt")
	}
	got, err := os.ReadFile(accepted)
	if err != nil || !bytes.Equal(got, f.Catalog) {
		t.Fatal("prior output changed")
	}
}

func localOptions(t *testing.T, f testFixture) options {
	t.Helper()
	dir := t.TempDir()
	bootstrap := filepath.Join(dir, "bootstrap.json")
	if err := os.WriteFile(bootstrap, f.Bootstrap, 0600); err != nil {
		t.Fatal(err)
	}
	hash := sha256.Sum256(f.Bootstrap)
	return options{
		bootstrap: bootstrap, bootstrapSHA256: hex.EncodeToString(hash[:]),
		state: filepath.Join(dir, "state"), output: filepath.Join(dir, "verified.json"),
	}
}

func serveFiles(files map[string][]byte) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		body, ok := files[r.URL.Path]
		if !ok {
			http.NotFound(w, r)
			return
		}
		_, _ = w.Write(body)
	}
}

func TestVerifiesExactCatalogAndReceiptsServingOrigin(t *testing.T) {
	f := fixture(t)
	opt := localOptions(t, f)
	server := httptest.NewTLSServer(serveFiles(f.V1))
	defer server.Close()
	opt.primary = server.URL + "/"
	var stdout bytes.Buffer
	if err := run(context.Background(), opt, server.Client(), &stdout); err != nil {
		t.Fatal(err)
	}
	got, err := os.ReadFile(opt.output)
	if err != nil || !bytes.Equal(got, f.Catalog) {
		t.Fatalf("catalog changed: %v", err)
	}
	hash := sha256.Sum256(f.Catalog)
	var receipt resultReceipt
	if err := json.Unmarshal(stdout.Bytes(), &receipt); err != nil {
		t.Fatal(err)
	}
	if receipt.Origin != opt.primary || receipt.CatalogSHA256 != hex.EncodeToString(hash[:]) {
		t.Fatalf("unexpected receipt: %#v", receipt)
	}
}

func TestPrimaryFailureUsesMirror(t *testing.T) {
	f := fixture(t)
	opt := localOptions(t, f)
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if strings.HasPrefix(r.URL.Path, "/primary/") {
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		r.URL.Path = strings.TrimPrefix(r.URL.Path, "/mirror")
		serveFiles(f.V1).ServeHTTP(w, r)
	}))
	defer server.Close()
	opt.primary, opt.mirror = server.URL+"/primary/", server.URL+"/mirror/"
	var stdout bytes.Buffer
	if err := run(context.Background(), opt, server.Client(), &stdout); err != nil {
		t.Fatal(err)
	}
	var receipt resultReceipt
	if err := json.Unmarshal(stdout.Bytes(), &receipt); err != nil {
		t.Fatal(err)
	}
	if receipt.Origin != opt.mirror {
		t.Fatalf("got origin %s", receipt.Origin)
	}
}

func TestRetainsCheckpointAcrossFailedPrimaryMirrorAndRestart(t *testing.T) {
	f := fixture(t)
	for _, expired := range []bool{false, true} {
		t.Run(map[bool]string{false: "later snapshot unavailable", true: "authenticated timestamp expired"}[expired], func(t *testing.T) {
			opt := localOptions(t, f)
			server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				if strings.HasPrefix(r.URL.Path, "/primary/") {
					r.URL.Path = strings.TrimPrefix(r.URL.Path, "/primary")
					if r.URL.Path == "/metadata/2.snapshot.json" {
						w.WriteHeader(http.StatusServiceUnavailable)
						return
					}
					if expired {
						serveFiles(f.V2Expired).ServeHTTP(w, r)
					} else {
						serveFiles(f.V2).ServeHTTP(w, r)
					}
					return
				}
				r.URL.Path = strings.TrimPrefix(r.URL.Path, "/mirror")
				serveFiles(f.V1).ServeHTTP(w, r)
			}))
			defer server.Close()
			opt.primary = server.URL + "/mirror/"
			if err := run(context.Background(), opt, server.Client(), &bytes.Buffer{}); err != nil {
				t.Fatal(err)
			}
			accepted := opt.output
			opt.output = filepath.Join(filepath.Dir(accepted), "candidate.json")
			opt.primary, opt.mirror = server.URL+"/primary/", server.URL+"/mirror/"
			var stdout bytes.Buffer
			if err := run(context.Background(), opt, server.Client(), &stdout); err == nil || stdout.Len() != 0 {
				t.Fatal("rollback produced a result")
			}
			if _, err := os.Stat(opt.output); !os.IsNotExist(err) {
				t.Fatal("failed attempt created an output")
			}
			opt.primary, opt.mirror = opt.mirror, ""
			if err := run(context.Background(), opt, server.Client(), &stdout); err == nil {
				t.Fatal("restart discarded the rollback checkpoint")
			}
			got, err := os.ReadFile(accepted)
			if err != nil || !bytes.Equal(got, f.Catalog) {
				t.Fatal("prior output changed")
			}
		})
	}
}

func TestRefusesWrongPinUnmarkedSuccessorAndTamperedTarget(t *testing.T) {
	f := fixture(t)
	for _, failure := range []string{"pin", "unmarked successor", "target"} {
		t.Run(failure, func(t *testing.T) {
			opt := localOptions(t, f)
			files := make(map[string][]byte)
			for path, content := range f.V1 {
				files[path] = content
			}
			switch failure {
			case "pin":
				opt.bootstrapSHA256 = strings.Repeat("0", 64)
			case "unmarked successor":
				files["/metadata/2.root.json"] = f.Unmarked
			case "target":
				for path, content := range files {
					if strings.HasPrefix(path, "/targets/") {
						changed := bytes.Clone(content)
						changed[0] = ' '
						files[path] = changed
					}
				}
			}
			server := httptest.NewTLSServer(serveFiles(files))
			defer server.Close()
			opt.primary = server.URL
			var stdout bytes.Buffer
			if err := run(context.Background(), opt, server.Client(), &stdout); err == nil || stdout.Len() != 0 {
				t.Fatal("untrusted input produced a receipt")
			}
			if _, err := os.Stat(opt.output); !os.IsNotExist(err) {
				t.Fatal("untrusted input reached output")
			}
		})
	}
}

func TestMarkedRootRotationRequiresBothKeysAndSurvivesRestart(t *testing.T) {
	f := fixture(t)
	opt := localOptions(t, f)
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/bad/metadata/2.root.json" {
			_, _ = w.Write(f.WrongSuccessor)
			return
		}
		if r.URL.Path == "/metadata/2.root.json" {
			_, _ = w.Write(f.Successor)
			return
		}
		serveFiles(f.V1).ServeHTTP(w, r)
	}))
	defer server.Close()
	opt.primary = server.URL + "/bad/"
	if err := run(context.Background(), opt, server.Client(), &bytes.Buffer{}); err == nil {
		t.Fatal("root signed only by the successor established trust")
	}
	opt.primary = server.URL
	if err := run(context.Background(), opt, server.Client(), &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}
	rootPath := filepath.Join(opt.state, opt.bootstrapSHA256, "2.root.json")
	stored, err := os.ReadFile(rootPath)
	if err != nil || !bytes.Equal(stored, f.Successor) {
		t.Fatalf("root not checkpointed: %v", err)
	}
	opt.output = filepath.Join(filepath.Dir(opt.output), "after-restart.json")
	if err := run(context.Background(), opt, server.Client(), &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(rootPath, f.WrongSuccessor, 0600); err != nil {
		t.Fatal(err)
	}
	opt.output = filepath.Join(filepath.Dir(opt.output), "after-untrusted-state.json")
	if err := run(context.Background(), opt, server.Client(), &bytes.Buffer{}); err == nil {
		t.Fatal("restart trusted a cached root without authenticating its chain from the bootstrap")
	}
}

func TestTransportRefusesRedirectAndBoundsChunkedBody(t *testing.T) {
	f := fixture(t)
	opt := localOptions(t, f)
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/redirect/metadata/2.root.json":
			http.Redirect(w, r, "/metadata/2.root.json", http.StatusFound)
		case "/oversize":
			w.WriteHeader(http.StatusOK)
			w.(http.Flusher).Flush()
			_, _ = w.Write([]byte("1234"))
		default:
			serveFiles(f.V1).ServeHTTP(w, r)
		}
	}))
	defer server.Close()
	opt.primary = server.URL + "/redirect/"
	if err := run(context.Background(), opt, server.Client(), &bytes.Buffer{}); err == nil || !strings.Contains(err.Error(), "302") {
		t.Fatalf("redirect was followed or hidden: %v", err)
	}
	base, err := httpsBase(server.URL)
	if err != nil {
		t.Fatal(err)
	}
	transport := boundedFetcher{client: server.Client(), origin: base}
	if _, err := transport.DownloadFileContext(context.Background(), server.URL+"/oversize", 3); err == nil {
		t.Fatal("chunked response escaped the byte cap")
	}
}

func TestCheckpointLockReleasesOnClose(t *testing.T) {
	f := fixture(t)
	opt := localOptions(t, f)
	first, err := openCheckpointStore(opt.state, opt.bootstrapSHA256, f.Bootstrap, 1)
	if err != nil {
		t.Fatal(err)
	}
	second, secondErr := openCheckpointStore(opt.state, opt.bootstrapSHA256, f.Bootstrap, 1)
	first.close()
	if secondErr == nil {
		second.close()
		t.Fatal("concurrent process handles both acquired the checkpoint lock")
	}
	third, err := openCheckpointStore(opt.state, opt.bootstrapSHA256, f.Bootstrap, 1)
	if err != nil {
		t.Fatal(err)
	}
	third.close()
}
