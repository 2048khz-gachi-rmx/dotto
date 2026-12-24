package sandbox

import (
	"strconv"
	"strings"
)

// The output budget shared with the bot: 10,000 characters total, the tail is
// kept, stderr keeps at least half when both streams overflow. See
// openspec/specs/sandbox-execution "Bounded Command Output".
const maxOutputChars = 10_000

// tailBuffer holds the last N bytes plus a count of dropped bytes, so a child
// emitting gigabytes cannot grow memory.
type tailBuffer struct {
	limit   int
	data    []byte
	dropped int64
}

func (t *tailBuffer) init(limit int) {
	t.limit = limit
	t.data = t.data[:0]
	t.dropped = 0
}

func (t *tailBuffer) write(chunk []byte) {
	if len(chunk) == 0 {
		return
	}
	t.data = append(t.data, chunk...)
	if overflow := len(t.data) - t.limit; overflow > 0 {
		t.data = append(t.data[:0], t.data[overflow:]...)
		t.dropped += int64(overflow)
	}
}

// rawText returns the buffered bytes as a string (used for short internal
// command output where no truncation is expected).
func (t *tailBuffer) rawText() string {
	return string(t.data)
}

func (t *tailBuffer) text(limit int) string {
	text := truncate(strings.ToValidUTF8(string(t.data), "\uFFFD"), limit)
	if t.dropped == 0 {
		return text
	}
	marker := "[... " + strconv.FormatInt(t.dropped, 10) + " bytes truncated]\n"
	runes := []rune(text)
	room := limit - len([]rune(marker))
	if room <= 0 {
		if len(runes) > limit {
			runes = runes[len(runes)-limit:]
		}
		return string(runes)
	}
	if len(runes) > room {
		runes = runes[len(runes)-room:]
	}
	return truncate(marker+string(runes), limit)
}

func capOutput(stdout, stderr string) (string, string) {
	out := []rune(stdout)
	errs := []rune(stderr)
	if len(out)+len(errs) <= maxOutputChars {
		return stdout, stderr
	}
	stderrCap := min(len(errs), max(maxOutputChars/2, maxOutputChars-len(out)))
	stdoutCap := min(len(out), maxOutputChars-stderrCap)
	return truncate(stdout, stdoutCap), truncate(stderr, stderrCap)
}

func truncate(text string, limit int) string {
	runes := []rune(text)
	if len(runes) <= limit {
		return text
	}
	if limit <= 0 {
		return ""
	}
	marker := "[... " + strconv.Itoa(len(runes)-limit) + " chars truncated]\n"
	m := []rune(marker)
	if len(m) >= limit {
		return string(runes[len(runes)-limit:])
	}
	return marker + string(runes[len(runes)-(limit-len(m)):])
}
