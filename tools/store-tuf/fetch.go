package main

import (
	"context"
	"crypto/tls"
	"errors"
	"io"
	"net"
	"net/http"
	"net/url"
	"path"
	"strings"
	"time"

	"github.com/theupdateframework/go-tuf/v2/metadata"
)

type boundedFetcher struct {
	client   *http.Client
	origin   *url.URL
	observed map[string][]byte
}

func newHTTPClient() *http.Client {
	return &http.Client{Transport: &http.Transport{
		DialContext:            (&net.Dialer{Timeout: 8 * time.Second}).DialContext,
		TLSClientConfig:        &tls.Config{MinVersion: tls.VersionTLS12},
		TLSHandshakeTimeout:    8 * time.Second,
		ResponseHeaderTimeout:  8 * time.Second,
		MaxResponseHeaderBytes: 64 << 10,
		DisableCompression:     true,
		ForceAttemptHTTP2:      true,
	}}
}

func (f *boundedFetcher) DownloadFile(rawURL string, limit int64, _ time.Duration) ([]byte, error) {
	ctx, cancel := context.WithTimeout(context.Background(), roleTimeout)
	defer cancel()
	return f.DownloadFileContext(ctx, rawURL, limit)
}

func (f *boundedFetcher) DownloadFileContext(ctx context.Context, rawURL string, limit int64) ([]byte, error) {
	u, err := url.Parse(rawURL)
	if err != nil || u.Scheme != "https" || u.Host != f.origin.Host || u.User != nil || u.Fragment != "" ||
		u.RawQuery != "" || u.ForceQuery || u.RawPath != "" || u.Path != path.Clean(u.Path) ||
		!strings.HasPrefix(u.Path, f.origin.Path) {
		return nil, errors.New("TUF request outside the configured HTTPS base")
	}
	if limit <= 0 {
		return nil, errors.New("invalid TUF download size limit")
	}
	limit = min(limit, maxCatalog)
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, u.String(), nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("Accept-Encoding", "identity")
	res, err := f.client.Do(req)
	if err != nil {
		return nil, err
	}
	defer res.Body.Close()
	if res.StatusCode != http.StatusOK {
		return nil, &metadata.ErrDownloadHTTP{StatusCode: res.StatusCode, URL: u.String()}
	}
	if (res.Header.Get("Content-Encoding") != "" && res.Header.Get("Content-Encoding") != "identity") || res.Uncompressed {
		return nil, errors.New("encoded TUF response refused")
	}
	if res.ContentLength > limit {
		return nil, errors.New("TUF response exceeds its byte limit")
	}
	data, err := readBounded(res.Body, limit)
	if err != nil {
		return nil, err
	}
	if path.Base(u.Path) == "timestamp.json" {
		f.observed[metadata.TIMESTAMP] = data
	} else if strings.HasSuffix(u.Path, ".snapshot.json") {
		f.observed[metadata.SNAPSHOT] = data
	}
	return data, nil
}

func readBounded(reader io.Reader, limit int64) ([]byte, error) {
	data, err := io.ReadAll(io.LimitReader(reader, limit+1))
	if err != nil {
		return nil, err
	}
	if int64(len(data)) > limit {
		return nil, errors.New("input exceeds its byte limit")
	}
	return data, nil
}
