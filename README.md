# Swoop

A voice and keyboard driven computer-use agent for Windows that runs on your own Claude Code login. Say or type what you want, and Swoop does it with the mouse, the keyboard and the Start menu, from a small bar on your screen.

Written in C# on .NET 10 with no NuGet packages. Speech is recognised on your PC.

> **Early project.** Swoop controls your real desktop and can make mistakes. Read [Safety and privacy](#safety-and-privacy) before using it. This is an independent project, not made or endorsed by Anthropic.

## What it does

- **Voice or typing.** Keep talking while it works: additions join the task, and "stop" stops it.
- **Fast paths.** Simple commands such as "scroll down", "new tab" or "open notepad" run locally, without a model call.
- **Its own pointer.** A separate on-screen pointer shows what it is doing. Many left clicks and scrolls go through UI Automation and leave your cursor where it is.
- **Draws on your screen.** Ask it to circle, highlight or point something out.
- **Guide mode.** "Show me how to ...", "walk me through ..." or "guide me ..." marks each step for you to take, without clicking or typing. It moves on when the screen changes or you say "next".
- **Spoken replies** (off by default). "Talk to me" reads short answers and questions aloud with Windows' voice; "stop talking" ends it (`"SpeakReplies"` in `bin\swoop.json`).
- **Long tasks.** "Keep going until the inbox is empty" keeps it working, with step and time limits.
- **Permission levels.** From asking before every action to never asking.
- **Model and reasoning level** can be picked from the bar, including an automatic choice.
- **Team mode** (on by default, with Sonnet or Auto). For longer work Sonnet can hand routine steps to Haiku with a short brief; Haiku gives the screen back when finished or in doubt, and Sonnet checks the result. The same safety checks apply to both, and both count in the token meters. Turn it off in the model menu or with `"TeamMode": false` in `bin\swoop.json`.
- **Usage in view.** Your plan limits, Swoop's own token count, and lasting preferences in a plain text file.

## Requirements

- Windows 10 or 11
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Claude Code](https://claude.com/claude-code), installed and logged in. Swoop runs it in the background and uses your plan's limits.
- A microphone and the speech files below, for voice only

## Install

```powershell
git clone https://github.com/bundashh/Swoop.git
cd Swoop
dotnet build src/Swoop -c Release -o bin
```

Then run `Start Swoop.cmd`. To check the Claude login and speech files first:

```powershell
.\"Start Swoop.cmd" --check
```

### Speech files (optional)

Swoop listens with [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx). Download these two archives and extract both into `vendor\asr` inside the project folder:

- [sherpa-onnx v2.0.4, Windows x64 shared libraries](https://github.com/k2-fsa/sherpa-onnx/releases/download/v2.0.4/sherpa-onnx-v2.0.4-win-x64-shared-MT-Release-no-tts.tar.bz2)
- [Nemotron streaming English speech model (int8)](https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemotron-speech-streaming-en-0.6b-160ms-int8-2026-04-25.tar.bz2)

Optional, for better accuracy: also extract `sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8` (its `.tar.bz2` in the sherpa-onnx [asr-models release](https://github.com/k2-fsa/sherpa-onnx/releases/tag/asr-models)) there, and each finished sentence is heard a second time with it.

They have their own licenses and are not part of this repository. The model uses about 750 MB of memory. Without these files Swoop still works with typing. To keep them elsewhere, set `SpeechDir` in `bin\swoop.json`.

## Use

| Control | Action |
|---|---|
| `Ctrl+Alt+Space` (or `Ctrl+Alt+S` if that is taken) | Turn the microphone on if it is off, otherwise type a command |
| `Ctrl+Alt+Q`, the top-left screen corner, say "stop", or press `Esc` twice quickly (your own keyboard; the key still reaches the app) | Stop |
| `Ctrl+Alt+X`, the X on the bar, or say "quit Swoop" | Quit completely |
| Usage ring | Plan limits and token counts |
| Broom, or say "clear context" | Forget the current conversation |
| Gear | Model, reasoning level and permissions |
| Microphone | Turn it on or off |
| Click the middle of the bar | Type a command |
| Right-click the bar | "Only act when I say Swoop first", permissions, memory file, quit |

The microphone is off each time Swoop starts, and the bar says "mic off". To have it open at launch, set `MicOnStart` to `true` in `bin\swoop.json`.

**With the microphone on, any sentence Swoop hears is treated as a command**, including a television or another person. Turn on "Only act when I say 'Swoop' first" if that matters.

Say "remember ..." to save a preference in `memory.md`, and "forget ..." to remove it.

## Safety and privacy

- **What leaves your PC:** for requests that need Claude, your words, a screenshot of the monitor with the front window, the list of controls on it, open window titles, a short record of the conversation and matching lines from `memory.md`. Close anything you do not want sent. Audio is not sent.
- **Confirmations:** by default Swoop asks before actions that look like sending, posting, deleting, buying, installing, signing out, shutting down, running commands or typing into a password field. A voice can refuse a confirmation but cannot approve it.
- **The checks are not a guarantee.** They read control names and window titles, so they can miss unlabelled icons, misleading labels and non-English interfaces. The "Never" permission level turns confirmations off.
- **Untrusted text:** web pages, emails and documents on screen could try to steer the model. Swoop is told to treat them as information, which reduces the risk without removing it.
- **Logs:** `logs\swoop.log` records requests and actions, including typed text. It stays on your PC and is excluded from git.

## Settings

Optional `bin\swoop.json`. Some defaults:

```json
{
  "Model": "claude-sonnet-5-6",
  "Effort": "medium",
  "Permission": "Normal",
  "MaxSteps": 30,
  "ShowPointer": true,
  "DryRun": false,
  "NeedSwoopFirst": false,
  "MicOnStart": false
}
```

The full list is in [`src/Swoop/Contracts.cs`](src/Swoop/Contracts.cs). Other options: `--once "task"` runs one task in the console, `--dry-run` decides but performs nothing, and `--observe` saves what would be sent without sending it.

## Status

Real desktop use is still limited. It has been tried mostly in a practice window and Calculator. The newest changes (clicking without moving your cursor, shorter waits, the reworked listening and bar) build but have not had a full test run or live testing. Expect rough edges, especially in browsers, chat and mail apps, and with administrator windows, which Swoop cannot control.

A simulated 14-task benchmark is in `tools/Bench`. It is a best case, not a measure of real apps.

## Development

```powershell
dotnet run -c Release --project tests/Swoop.Tests
```

| Path | Contents |
|---|---|
| `src/Swoop/Agent` | Agent loop, action parser, local commands, risk checks, memory |
| `src/Swoop/Claude` | The Claude Code process and its streaming protocol |
| `src/Swoop/Desktop` | Screen capture, UI Automation, input, app launching |
| `src/Swoop/Voice` | Microphone and local speech recognition |
| `src/Swoop/Ui` | The bar, menus, pointer and drawing |
| `src/Sandbox` | A harmless practice app for trying real input |
| `tools/Bench` | The simulated benchmark |

Issues and pull requests are welcome.

## License

[MIT](LICENSE)
A fast assistant that operates a Windows PC from plain-language requests.

## What it is

Swoop is a voice and keyboard driven computer-use agent for Windows. You tell it what you want, and it works your PC for you using your own Claude Code login.

## What it can do

It takes fast paths, moves its own pointer, draws on screen to show and explain things, and handles long tasks. It also has permission levels, a model picker and a usage view.

## How it is built

Swoop is written in C# on .NET 10 with no NuGet packages, and speech recognition runs locally.

## Status

This is an early project.
