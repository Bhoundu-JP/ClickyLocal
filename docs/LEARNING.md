# Learning from your chats

Clicky can improve its local model from your own use. The loop has four steps. Everything runs on your PC.

```
use Clicky  ->  rate answers  ->  build a dataset  ->  fine-tune (Unsloth)  ->  run in Ollama
```

## 1. Record (in ClickyLocal)

`TraceLog.cs` appends one JSON line per AI answer to `%APPDATA%\ClickyLocal\traces\traces.jsonl`:

```json
{"type":"trace","id":"a1b2c3d4e5f6","ts":"2026-12-09T10:00:00Z","query":"What is CSS?","result":"CSS controls how a web page looks.","source":"screen","model":"qwen3.5:4b","engine":"local","outcome":"success"}
{"type":"feedback","id":"a1b2c3d4e5f6","feedback":1.0}
```

- `source` is `screen` (a plain question) or `agent` (a PC action with tools).
- Only the question and the answer text are stored. Screenshots are not stored.
- Switch it off: set `LearnFromChats` to `false` in `%APPDATA%\ClickyLocal\settings.json`.

## 2. Rate

Right after an answer, say:

| You say | Score |
|---|---|
| "good answer", "that was right", "thumbs up" | 1.0 |
| "wrong answer", "that was wrong", "thumbs down" | 0.0 |

The rating applies to the newest answer.

## 3. Build a dataset (in the ClickyTrain folder)

`make_dataset.py` keeps an exchange only when it:
- was rated 0.7 or higher (or any rating, with `--include-unrated`),
- is a plain `screen` exchange (agent exchanges are skipped, see below),
- has an answer of 3 to 250 words,
- is not a duplicate,
- has no password, key, token or number-like secret.

## 4. Train and run

`run-train.ps1` builds the dataset, then fine-tunes. `run-export.ps1 -Name clicky-tuned` makes a GGUF file and registers it in Ollama. Then set the model to `clicky-tuned` in Clicky.

## Why agent exchanges are left out

The agent stores only its final spoken sentence, not the tool calls behind it. Training on that can teach the model to answer without calling its tools, which breaks PC actions. A later version can record full tool-call traces to fix this.

## Credit

The loop (record exchanges with a quality score, mine the good ones into training pairs) follows ideas from research on local personal AI, such as the OpenJarvis project from Stanford (Apache 2.0). No code was copied. This implementation is original.
