# Discovery Coach

Zava is a **fictional bank**. This standalone Windows app helps a rep practice moving between a business conversation and a personal need without treating either a model or a CRM record as permission to make an introduction. Six synthetic calls cover a home move, protection and succession, a new consultancy, treasury, refusal, and a comprehensive owner conversation.

## Try exactly the same conversation two ways

Extract the matching [private release](https://github.com/npuneil/Discovery-Coach/releases) ZIP. On an NVIDIA Ultra or Snapdragon use `win-arm64`; on Intel use `win-x64`. Start the launcher for your target (for example `Start-ultra-32.cmd`). **Authored rehearsal** works without models, credentials, Python or a live Dynamics tenant.

1. Select **Owner home move** and press **Next turn** twice. The rep sees the customer's words and a question grounded in `TURN-02`. With **Read mock Dynamics 365 via MCP** unchecked, no server starts, no tool is listed or called, and no CRM record is shown.
2. Check **Read mock Dynamics 365 via MCP** in the banker view. On the *same* turn the rep sees Example Studio (`ZAC-102`), its owner team and an already-open business account check-in (`ZACT-202`). The added prep step is to review that activity instead of duplicating follow-up. Expand nothing: the protocol trace and lookup time appear under the card.
3. Uncheck it: the card and trace disappear, but the transcript, question and permissions stay the same. Change scenario, profile or reset to clear the previous lookup. Try **Owner declines**: an existing service activity does not override the customer's refusal.

| What the rep sees | Conversation only | Mock D365 via MCP |
|---|---|---|
| Speech, question, turn citations and permission checks | From the selected conversation | Same conversation, unchanged |
| Account, owner and existing activity | Not retrieved | Synthetic account/activity IDs, visibly separate from turn evidence |
| CRM work | No MCP client, child process or call | Local stdio handshake, tool discovery, one read-only `tools/call` |
| Referral or CRM write | None | None |

| Same customer, same turn: conversation only | Same turn after a mock Dynamics read |
|---|---|
| ![Rep sees the customer's mortgage question and no CRM record](docs/screenshots/01-conversation-only.png) | ![The same question remains alongside the existing business account check-in and MCP trace](docs/screenshots/02-mock-d365.png) |

**MCP is real; D365 is mocked.** The app uses the official .NET MCP SDK to start its **own executable** as a short-lived stdio server (`--mock-d365-server`). The only tool is `d365_read_relationship`; the sole argument is a shipped synthetic `scenarioId`. There is no network transport, configurable tenant URL, authentication, transcript upload or write tool. The app validates the returned schema and scenario ID, times out missing replies, and discards results from canceled or superseded reads. Failure is visible; it never becomes a fabricated CRM record. The rep, not the model, initiates the lookup. CRM data is not fed into model prompts or consent checks.

## Live local models

Turn off authored rehearsal, review the profile's model IDs, then **Load**. Enable **Prepare/download** separately if the exact models/provider are not cached. Models are not in the ZIP. Live speech transcribes bundled synthetic WAVs; local reasoning drafts questions and optional Spanish captions. If a draft is malformed or fails a safety check, the rep sees a withheld suggestion and can continue from the heard turn; no authored question replaces it. No microphone or real customer recording is used.

**A refusal survives the next turn.** Discussion and introduction each show `Not recorded`, `Granted`, or `Declined` with the source turn when known. A grant requires a matching explicit clause in both the customer's transcribed words and that synthetic turn's script. A recognized refusal in either can veto a grant. Neutral turns, a narrower evidence window, an unusable model draft, and a CRM lookup cannot undo a refusal. Resetting the conversation clears both decisions. This is a conservative check for the six fixtures, not a way to capture consent from real customers. The model generates only a question; the app supplies the permission guidance.

Foundry Local 2.1 runs in-process, not in the MCP server. Model/provider setup and operational telemetry can use the network; local inference is not an air-gap guarantee. Discussion and introduction are separate. No eligibility decision, product recommendation, legal/tax advice, account opening or referral occurs. Interactive sessions are not auto-saved. Explicit test exports contain synthetic transcripts and outputs; SDK operational logs may also exist.

## Build and replay

Use Windows with the .NET 10 SDK. Run from the checkout:

```powershell
.\tools\Build-Coach.ps1 -Runtime all -Package -InstallShortcut
.\Start-Coach.ps1 -Profile ultra-32 -Rehearsal
```

For a portable SDK, pass `-DotnetPath` to the build script or set `DISCOVERY_COACH_DOTNET`. The ZIPs are self-contained; the embedded runtimes retain their respective licenses.

In an extracted package, run both modes headlessly without loading a model:

```powershell
$exe = '.\Zava.DiscoveryCoach.exe'
foreach ($mode in 'none','mock') {
    Start-Process $exe -Wait -ArgumentList "--replay --profile ultra-32 --scenario owner-home-move --turns 2 --crm $mode --output $mode.json"
}
```

`--list-profiles` reports all targets and hardware mismatches without inference or MCP calls. `--live-test` runs real inference on compatible hardware. Replays and live tests use the profile's residency and caption defaults; `--sequential`/`--parallel` and `--captions`/`--no-captions` are explicit overrides. `--prepare` permits downloads only with `--live-test`; it is not a download-only test. Headless commands reject unknown or repeated options instead of guessing. In particular, two `--crm` choices make no lookup, and two `--output` destinations leave both files untouched.

## Device acceptance

See [DEVICE-MODELS.md](DEVICE-MODELS.md) for all ten targets and the distinction between software coverage and hardware measurement. `tests\device_matrix.py` compares the actual packaged executables with and without MCP across all six calls. `tools\Test-PhysicalDevice.ps1` (also shipped in each ZIP) runs both modes with real models on the device in front of you.

From a checkout, `python tests\live_scenarios.py --profile ultra-16` runs **all six complete calls in both modes** using prepared models. Set `--exe`, `--model-cache` or `--reasoning-model` to check a particular release or supported exact variant. The run verifies live speech, actual providers and context limits, refusal handling, and mode-to-mode equality of the transcript, permissions and evidence. It reports shown versus withheld questions separately and flags a call with no usable question. It never requests a download. Release acceptance results are supplied alongside the ZIPs; counts of displayed questions are not a measure of advice quality.
