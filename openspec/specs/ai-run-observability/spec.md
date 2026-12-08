# ai-run-observability Specification

## Purpose
What a caller can see about an `/ai` run: live progress while the agent is working, the turn
budget, a post-run transcript of what the agent actually did, and a summary footer on the answer.

## Requirements

### Requirement: Live Run Activity

While an agent run executes tool calls, the bot SHALL update the run's message in place with the
most recent tool calls, so a long run looks different from a slow answer. Edits SHALL be coalesced
to roughly one per second per run. A run that makes no tool calls SHALL NOT produce an activity
update.

#### Scenario: Activity appears during a run

- **WHEN** a run executes its first tool call
- **THEN** the run's message is updated with a line naming that tool call

#### Scenario: Recent calls replace older ones

- **WHEN** a run has executed more than five tool calls
- **THEN** the activity shows only the five most recent calls, not the full history

#### Scenario: Edits are coalesced

- **WHEN** five tool calls complete within one second
- **THEN** the bot sends at most one message edit for that second

#### Scenario: No tool calls, no activity

- **WHEN** a run answers without calling any tool
- **THEN** no intermediate activity update is shown before the answer

### Requirement: Tool Call Preview

Each recorded tool call SHALL carry the tool name, an argument preview and, once it completes, the
tool's result object as returned. Results SHALL be typed: a plain text result carries only its
model-facing
`Text`; a sandbox command result also carries `ExitCode`, `Stdout` and `Stderr`, and reports
failure when the exit status is non-zero. Text and previews SHALL be collapsed to single-line text
and truncated with a truncation marker when cut: arguments to 120 characters, results to 180.

#### Scenario: Long command is truncated

- **WHEN** a tool is called with an argument longer than 120 characters
- **THEN** the recorded preview contains at most 120 characters plus a truncation marker

#### Scenario: A command's status and streams are recorded

- **WHEN** a sandbox command exits non-zero after writing to stderr
- **THEN** the recorded result carries the exit status and both streams, and reports failure

#### Scenario: The rendered stream matches the outcome

- **WHEN** a command wrote to both streams
- **THEN** a successful command shows stdout and a failed one shows stderr, falling back to the
  other stream when the preferred one is empty

#### Scenario: A text result carries no status

- **WHEN** a tool that is not a sandbox command completes
- **THEN** its recorded result is text-only and NOT marked failed, whatever the text says

#### Scenario: Silent success is not padded

- **WHEN** a shell command exits zero without output
- **THEN** the rendered call has no result part

#### Scenario: Multiline output is collapsed

- **WHEN** a tool returns output containing newlines
- **THEN** the recorded result preview is a single line

#### Scenario: Failed call is marked

- **WHEN** a tool call fails (non-zero exit status, or a tool-reported failure)
- **THEN** the recorded call is marked as failed

#### Scenario: A cancelled call has no result

- **WHEN** a tool throws `OperationCanceledException`
- **THEN** the call's result text is "Cancelled", no typed result is recorded, and the exception propagates

#### Scenario: An unknown tool is reported as text

- **WHEN** the model calls a tool that is not advertised for the request
- **THEN** the calls and results show a text result naming the unknown tool, not a failed call

### Requirement: Activity Line Format

A rendered call SHALL be `-# <Tool>: `<args>` **#>** [<exit>] `<output>``. The bracketed exit status
SHALL appear only when it was non-zero; both previews SHALL be inline code; a backtick inside either
preview SHALL be replaced so the span stays intact.

#### Scenario: Successful call omits the exit status

- **WHEN** a command exits zero after printing output
- **THEN** the line names the tool, the command and the output, with no bracketed status

#### Scenario: Failed call names the exit status

- **WHEN** a command exits non-zero
- **THEN** the line carries `[<n>]` between `**#>**` and the output

#### Scenario: Backticks in the content do not break the formatting

- **WHEN** a command or its output contains a backtick
- **THEN** the backtick is replaced before the preview is wrapped in a code span, so the span stays
  intact

### Requirement: Turn Budget

A run SHALL be limited to a configurable number of turns (default 20), where a turn is one model
response and may request any number of tool calls. Once the limit is reached, tool calls requested
in later turns SHALL NOT be executed, and the model SHALL receive a result explaining that the
limit was reached and that it must answer with the information it has.

#### Scenario: Call beyond the limit is refused

- **WHEN** the model requests a tool call in a turn past the limit
- **THEN** the tool does not execute and the model receives a turn-limit notice

#### Scenario: Several calls in one turn are all allowed

- **WHEN** the model requests several tool calls in the same response, within the limit
- **THEN** every one of them executes, and they all count towards the same turn

#### Scenario: A delivery tool still runs past the limit

- **WHEN** the model uploads a file in a turn past the limit
- **THEN** the upload executes so the file reaches the user, while other tool calls in that turn are still refused

#### Scenario: Configured limit is honoured

- **WHEN** the turn limit is configured to a value other than the default
- **THEN** the run allows exactly that many turns of tool calls before refusing further ones

### Requirement: The session shape is fixed at start

The tool list and the system prompt SHALL be decided once, when the run starts, and every request
the model sees during that run SHALL carry them unchanged. The turn limit SHALL be enforced by
denying tool calls, never by removing tools, emptying the tool list or changing the tool mode.

#### Scenario: The tool list never shrinks

- **WHEN** a run reaches its turn limit and further calls are denied
- **THEN** the following requests still advertise the same tools to the model

#### Scenario: The system prompt is stable

- **WHEN** a run uses several turns
- **THEN** every request carries the same system prompt in the same position

#### Scenario: The loop's hard limit never bites first

- **WHEN** a run uses more turns than the loop's backstop `HardTurnLimit` allows before the budget
  hook stops it
- **THEN** the tool list is still advertised on every request, because the configured turn budget is
  validated to stay below `HardTurnLimit` rather than relying on the framework's iteration cap

#### Scenario: A run never ends on an unanswered call

- **WHEN** a run somehow ends with a tool call instead of an answer
- **THEN** the user receives a short notice that the run ran out of turns, never an empty message
  and never the raw tool call

### Requirement: Turn Limit Warnings

The run SHALL warn the model before the limit is reached: a warning five turns before the limit
saying it is approaching, and a warning on the turn before the last saying it is the last turn and
the model must respond. Warnings SHALL be delivered with the tool result so the model sees them in
its own turn, and SHALL be delivered once per turn however many calls that turn contains.

#### Scenario: Approaching warning

- **WHEN** a tool call in the turn numbered `limit - 5` completes
- **THEN** its result carries a warning that the limit is approaching

#### Scenario: Last-turn warning

- **WHEN** a tool call in the turn numbered `limit - 1` completes
- **THEN** its result carries a warning that it is the last turn and the model must respond

#### Scenario: Warning appears once per turn

- **WHEN** several tool calls complete in a warning turn
- **THEN** only the first of their results carries the warning

#### Scenario: No warning before the threshold

- **WHEN** a tool call completes well before the warning thresholds
- **THEN** its result carries no turn-limit warning

### Requirement: Turn Limit Disclosure

The agent's system prompt SHALL state that the number of turns is limited, that a turn may
contain several tool calls, and that the model will be warned when approaching the limit and on
its last turn. The statement is part of the tool section, so a run with tools disabled (sandbox off)
renders no turn-limit disclosure.

#### Scenario: Prompt mentions the limit

- **WHEN** the system prompt for a chat assistant run is rendered
- **THEN** it contains a statement that the run has a limited number of turns with advance warnings

### Requirement: Run Transcript

The final answer SHALL include the recorded tool calls when the run reached the configured
transcript threshold, or when the caller forces it. The threshold is unset by default, meaning the
turn limit, and SHALL be overridable through configuration. Failed tool calls alone SHALL NOT
trigger the transcript.

#### Scenario: Short successful run omits the transcript

- **WHEN** a run completes successfully in fewer turns than the threshold and no transcript was
  requested
- **THEN** the final answer contains no tool transcript

#### Scenario: Long run includes the transcript

- **WHEN** a run reaches the transcript turn threshold (the turn limit, unless configured)
- **THEN** the final answer lists the recorded tool calls

#### Scenario: A failed call alone does not include the transcript

- **WHEN** a short run has one or more failed tool calls but stayed under the turn threshold
- **THEN** the final answer contains no tool transcript

#### Scenario: Caller forces the transcript

- **WHEN** the caller requests verbose output
- **THEN** the final answer lists the recorded tool calls regardless of turn count

#### Scenario: Transcript respects the message limit

- **WHEN** the recorded calls would push the final message over Discord's message limit
- **THEN** the transcript is trimmed, older calls are summarised as a count, and the message
  remains within the limit

### Requirement: Overflow Answer Attachment

When the composed final message would exceed Discord's 2000-character limit, the bot SHALL attach
the complete answer text (including the transcript and attachment links) as a text file named
`answer.txt`, and keep the prompt line, an excerpt of the answer, a note naming the attachment and
the footer in the message. The answer body is never silently truncated — whatever the message cannot
show of it is present in the file. The prompt line is a pointer to the message being answered, not
part of the answer, so a clipped prompt line is not repeated in the file.

#### Scenario: Long answer is attached, not trimmed

- **WHEN** the answer alone exceeds Discord's message limit
- **THEN** the message carries the prompt line, an excerpt, the attachment note and the footer, and
  `answer.txt` contains the full answer

#### Scenario: Transcript survives the overflow

- **WHEN** an overflowing answer also has a transcript to show
- **THEN** the transcript is included in `answer.txt` rather than dropped

#### Scenario: Short answers get no attachment

- **WHEN** the composed message fits within the limit
- **THEN** no `answer.txt` is attached

### Requirement: Run Footer

Every completed run's final answer SHALL end with a summary line stating the number of turns, the
elapsed run time and the number of files delivered, followed by the session id when the run has one.

#### Scenario: Footer reports the run

- **WHEN** a run finishes and its answer is sent
- **THEN** the answer ends with a line reporting turn count, duration and delivered file count, and
  the session id the answer can be forked from
