# ClickyLocal

A voice-first AI companion for Windows that runs on your own PC. Hold a hotkey (or say "Hey Clicky"), ask a question, and Clicky looks at your screen, answers out loud, and points at things with an on-screen pointer. It can also act on the PC for you: open apps, use Chrome, set reminders, run research in the background, and more.

By default everything runs locally: the language model (Ollama), speech recognition (whisper.cpp) and the voice (Piper). You can optionally switch to any OpenAI-compatible online API.

> ClickyLocal is an independent project. It is inspired by the Clicky idea but is a separate code base.

## Features

**Talk to it**
- Push-to-talk: hold `Ctrl + Alt` (configurable: `Ctrl + Shift` or `Alt + Shift`). Hold the third modifier key as well to dictate (the speech is typed instead of answered).
- Wake word: say "Hey Clicky" to talk without a shortcut. The microphone is read on this PC only.
- Double-tap `Ctrl` to open a typing box.
- Spoken answers stream sentence by sentence, so speech starts before the full answer is ready.

**See and point**
- Takes a screenshot (all screens by default) and answers questions about it.
- Finds named controls through Windows UI Automation and points at them. For apps without accessible controls, it falls back to the vision model.
- A coloured buddy and pointer on screen show where to look.

**Act on the PC (tool-using agent)**
- Requests that ask Clicky to do something go to an agent that calls a fixed set of tools: apps and windows, keyboard and clipboard, system status, media playback, and shell commands.
- Read-only commands run without asking. Risky actions show an Allow / Deny panel first (can be turned off in settings).

**Chrome control**
- A small Chrome extension (`extension/`, "Clicky Local Bridge") lets Clicky search Google and read or use pages in your own Chrome.
- The extension talks only to Clicky on this PC (localhost). Both sides prove they share a secret before anything is allowed.
- Clicky never fills password or payment fields.

**Assistant tools**
- To-do list, reminders ("remind me at 5pm to send the report"), and a daily briefing.
- Background jobs (read-only research that runs while you do something else) and repeating routines.
- Memory: "remember that..." and "forget...", and standing preferences ("from now on, keep answers short").

**Learn from you (optional fine-tuning)**
- Clicky saves each question and answer on this PC (`%APPDATA%\ClickyLocal\traces\traces.jsonl`). Nothing is sent anywhere. Turn it off with `LearnFromChats` in `settings.json`.
- Say "good answer" or "that was wrong" after a reply to rate it. Good, rated answers can become training data.
- A separate training folder (not in this repo, so your chats stay private) turns the rated chats into a dataset and fine-tunes the local model with Unsloth, then loads it into Ollama. See [docs/LEARNING.md](docs/LEARNING.md).

**Extend it**
- Skills (markdown files with a front-matter header), plugins, and MCP servers over standard input and output.
- Universal AI memory: reads saved conversations from other AI apps in a folder you choose. It is switched off automatically while the online API is in use, so old chats never leave the PC.

**Stays out of your way**
- Game mode: when a game or full-screen app is in front, Clicky frees the GPU, RAM and CPU used by the model and speech, then wakes up again afterwards.
- The interface is a pill at the top-centre of the screen. Hover over it to open a small resizable dashboard with Voice, Chat and Settings views.

## Requirements

| Needed | For |
|---|---|
| Windows 10 or 11 (64-bit) | The app (WPF and Windows Forms) |
| .NET 9 SDK | Building from source |
| [Ollama](https://ollama.com) | The local language model |
| Piper voice files | Offline speech (stored in `%APPDATA%\ClickyLocal\piper`) |
| whisper.cpp server and a `ggml-*.bin` model | Offline speech recognition |
| Google Chrome (optional) | The browser bridge extension |
| An OpenAI-compatible API key (optional) | The online engine |

The code finds the whisper.cpp server and models next to Clicky's Piper folder, with an OpenWhispr install as a fallback. See `WhisperServer.cs` and `PiperTts.cs`.

## Build and run

```powershell
dotnet build -c Release
.\bin\Release\net9.0-windows\ClickyLocal.exe
```

A developer check runs one research job without the interface and writes the result to `selftest.txt`:

```powershell
.\bin\Release\net9.0-windows\ClickyLocal.exe --selftest-job "your topic"
```

Only one copy of the app runs at a time (a named mutex).

## Install the Chrome extension

1. Start ClickyLocal once. It copies the extension next to its data and writes the port and secret into its config.
2. Open `chrome://extensions` and turn on Developer mode.
3. Choose **Load unpacked** and select the extension folder (or this repo's `extension/` folder).

## Settings

Settings live in `%APPDATA%\ClickyLocal\settings.json` and are edited in the app. Main defaults:

| Setting | Default |
|---|---|
| Engine | `local` (Ollama) |
| Local model | `qwen3.5:4b` at `http://localhost:11434` |
| Online API base URL | `https://integrate.api.nvidia.com/v1` |
| Online model | `deepseek-ai/deepseek-v4.1-flash` |
| Voice | `en_US-lessac-medium` |
| Hotkey | `Ctrl+Alt` |
| Browser bridge port | `47821` |
| Ask before risky actions | on |
| Game mode (auto) | on |
| Wake word | on |

The online API key is stored encrypted for your Windows user (DPAPI), never as plain text. The universal-memory path defaults to `D:\AI Memory`. Change it in settings if your folder is elsewhere.

## Privacy

- Local by default: model, speech recognition and voice all run on this PC.
- With the online API selected, Clicky asks before sending a page's text or clipboard online, and screenshots are sent only if you turn on API vision.
- The Chrome bridge listens only on this PC.
- A debug log is kept in `%APPDATA%\ClickyLocal\debug.log` (on by default, can be turned off).

## Project layout

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for what each source file does.

```
ClickyLocal/
├── Program.cs            Entry point and wiring
├── Companion.cs          Main brain: routes each request
├── NotchWindow.cs        Top-centre pill and dashboard
├── SettingsPages.cs      Settings screens
├── extension/            Chrome extension (Manifest V3)
└── docs/                 Architecture notes
```

## Tech stack

C# on .NET 9 · WPF + Windows Forms · NAudio · System.Speech (fallback voice) · Ollama · whisper.cpp · Piper · Chrome Manifest V3 extension · Model Context Protocol (stdio)

## Status

Personal project, private repository. No license has been chosen yet, so all rights are reserved by default.
