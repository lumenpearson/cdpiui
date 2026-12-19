package main

import (
	"bytes"
	"crypto"
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"testing/synctest"
	"time"

	"github.com/sigstore/sigstore/pkg/signature"
	"github.com/theupdateframework/go-tuf/v2/metadata"
)

func TestReceiptUsesEarliestAcceptedMetadataExpiry(t *testing.T) {
	const expected = "2097-01-01T00:00:00Z"
	expiry, err := time.Parse(time.RFC3339, "2097-01-01T02:00:00.123456789+02:00")
	if err != nil {
		t.Fatal(err)
	}
	for _, role := range []string{metadata.ROOT, metadata.TIMESTAMP, metadata.SNAPSHOT, metadata.TARGETS} {
		t.Run(role, func(t *testing.T) {
			f := fixtureWithExpiry(t, role, expiry)
			opt := localOptions(t, f)
			server := httptest.NewTLSServer(serveFiles(f.V1))
			defer server.Close()
			opt.primary = server.URL
			var stdout bytes.Buffer
			if err := run(t.Context(), opt, server.Client(), &stdout); err != nil {
				t.Fatal(err)
			}
			var receipt struct {
				ExpiresUTC string `json:"expiresUtc"`
			}
			if err := json.Unmarshal(stdout.Bytes(), &receipt); err != nil {
				t.Fatal(err)
			}
			if receipt.ExpiresUTC != expected {
				t.Fatalf("expiresUtc = %q, want %q", receipt.ExpiresUTC, expected)
			}
		})
	}
}

func TestCatalogExpiryDuringTargetDownloadPreservesCheckpoint(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		const validity = 3 * time.Second
		f := fixtureWithExpiry(t, metadata.TIMESTAMP, time.Now().Add(validity))
		opt := localOptions(t, f)
		opt.primary = "https://store.example.test/"
		transport := testRoundTripper(func(req *http.Request) (*http.Response, error) {
			if strings.HasPrefix(req.URL.Path, "/targets/") {
				time.Sleep(validity)
			}
			response := httptest.NewRecorder()
			serveFiles(f.V1).ServeHTTP(response, req)
			return response.Result(), nil
		})
		var stdout bytes.Buffer
		err := run(t.Context(), opt, &http.Client{Transport: transport}, &stdout)
		if err == nil || !strings.Contains(err.Error(), "expired") || stdout.Len() != 0 {
			t.Fatalf("expired catalog produced a result: error %v, receipt %q", err, stdout.String())
		}
		if _, err := os.Stat(opt.output); !os.IsNotExist(err) {
			t.Fatalf("expired catalog reached output: %v", err)
		}
		checkpoint := filepath.Join(opt.state, opt.bootstrapSHA256)
		for role, path := range map[string]string{
			"2.root.json": "/metadata/2.root.json", "timestamp.json": "/metadata/timestamp.json",
			"snapshot.json": "/metadata/1.snapshot.json", "targets.json": "/metadata/1.targets.json",
		} {
			got, err := os.ReadFile(filepath.Join(checkpoint, role))
			if err != nil || !bytes.Equal(got, f.V1[path]) {
				t.Fatalf("accepted %s checkpoint was lost: %v", role, err)
			}
		}
	})
}

type testRoundTripper func(*http.Request) (*http.Response, error)

func (transport testRoundTripper) RoundTrip(req *http.Request) (*http.Response, error) {
	return transport(req)
}

func fixtureWithExpiry(t *testing.T, earliestRole string, expiry time.Time) testFixture {
	t.Helper()
	publicKey, privateKey, err := ed25519.GenerateKey(nil)
	if err != nil {
		t.Fatal(err)
	}
	signer, err := signature.LoadSigner(privateKey, crypto.Hash(0))
	if err != nil {
		t.Fatal(err)
	}
	key, err := metadata.KeyFromPublicKey(publicKey)
	if err != nil {
		t.Fatal(err)
	}
	roleExpiry := func(role string) time.Time {
		if role == earliestRole {
			return expiry
		}
		return expiry.Add(time.Hour)
	}
	root := metadata.Root(expiry.Add(-time.Second))
	root.Signed.UnrecognizedFields = map[string]any{"cdpiuiTestOnly": true}
	for _, role := range []string{metadata.ROOT, metadata.TIMESTAMP, metadata.SNAPSHOT, metadata.TARGETS} {
		if err := root.Signed.AddKey(key, role); err != nil {
			t.Fatal(err)
		}
	}
	bootstrap := signedFixtureBytes(t, root, signer)
	root.Signed.Version++
	root.Signed.Expires = roleExpiry(metadata.ROOT)
	root.ClearSignatures()

	catalog := fixture(t).Catalog
	target, err := metadata.TargetFile().FromBytes(catalogName, catalog, "sha256")
	if err != nil {
		t.Fatal(err)
	}
	targets := metadata.Targets()
	targets.Signed.Expires = roleExpiry(metadata.TARGETS)
	targets.Signed.Targets[catalogName] = target
	targetsBytes := signedFixtureBytes(t, targets, signer)
	snapshot := metadata.Snapshot()
	snapshot.Signed.Expires = roleExpiry(metadata.SNAPSHOT)
	snapshot.Signed.Meta["targets.json"] = fixtureLink(targetsBytes)
	snapshotBytes := signedFixtureBytes(t, snapshot, signer)
	timestamp := metadata.Timestamp()
	timestamp.Signed.Expires = roleExpiry(metadata.TIMESTAMP)
	timestamp.Signed.Meta["snapshot.json"] = fixtureLink(snapshotBytes)
	return testFixture{Bootstrap: bootstrap, V1: map[string][]byte{
		"/metadata/2.root.json":                            signedFixtureBytes(t, root, signer),
		"/metadata/timestamp.json":                         signedFixtureBytes(t, timestamp, signer),
		"/metadata/1.snapshot.json":                        snapshotBytes,
		"/metadata/1.targets.json":                         targetsBytes,
		"/targets/" + hashHex(catalog) + "." + catalogName: catalog,
	}}
}

func signedFixtureBytes[T metadata.Roles](t *testing.T, role *metadata.Metadata[T], signer signature.Signer) []byte {
	t.Helper()
	if _, err := role.Sign(signer); err != nil {
		t.Fatal(err)
	}
	data, err := role.ToBytes(false)
	if err != nil {
		t.Fatal(err)
	}
	return data
}

func fixtureLink(data []byte) *metadata.MetaFiles {
	digest := sha256.Sum256(data)
	return &metadata.MetaFiles{Version: 1, Length: int64(len(data)), Hashes: metadata.Hashes{"sha256": digest[:]}}
}
