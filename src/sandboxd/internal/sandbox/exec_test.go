package sandbox

import (
	"strings"
	"testing"
	"unicode/utf8"
)

func TestCapOutputSharedBudget(t *testing.T) {
	s, e := capOutput(strings.Repeat("s", 9000), strings.Repeat("e", 200))
	if len([]rune(s)) != 9000 || len([]rune(e)) != 200 {
		t.Fatalf("small streams were truncated: %d/%d", len([]rune(s)), len([]rune(e)))
	}
	s, e = capOutput(strings.Repeat("s", 20000), strings.Repeat("e", 100))
	if len([]rune(e)) != 100 || len([]rune(s))+len([]rune(e)) > maxOutputChars {
		t.Fatalf("stderr starved or budget exceeded: %d/%d", len([]rune(s)), len([]rune(e)))
	}
	s, e = capOutput(strings.Repeat("e", 20000), strings.Repeat("s", 100))
	if len([]rune(s))+len([]rune(e)) > maxOutputChars {
		t.Fatalf("budget exceeded: %d/%d", len([]rune(s)), len([]rune(e)))
	}
}

func TestTailBufferBounded(t *testing.T) {
	var tail tailBuffer
	tail.init(4000)
	chunk := make([]byte, 1024)
	for i := range chunk {
		chunk[i] = byte(i)
	}
	var written int64
	for i := 0; i < 10000; i++ {
		tail.write(chunk)
		written += int64(len(chunk))
		if len(tail.data) > 4000 {
			t.Fatalf("buffer grew to %d", len(tail.data))
		}
	}
	if tail.dropped != written-4000 {
		t.Fatalf("dropped = %d, want %d", tail.dropped, written-4000)
	}
	text := tail.text(maxOutputChars)
	if !utf8.ValidString(text) {
		t.Fatal("output is not valid UTF-8")
	}
	if !strings.Contains(text, "truncated") {
		t.Fatalf("missing truncation marker: %q", text[:60])
	}
}

func TestTimeoutTiers(t *testing.T) {
	if timeoutSeconds("short") != 5 || timeoutSeconds("long") != 300 || timeoutSeconds("") != 20 || timeoutSeconds("weird") != 20 {
		t.Fatal("timeout tiers changed")
	}
}
