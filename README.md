<p align="center"><img src="docs/images/logo.png" width="128" alt="Octus logo"></p>
<h1 align="center">Octus</h1>
<p align="center"><b>Talk to your Windows PC. It does the clicking.</b><br>
Voice control in English and Spanish, with the Claude Code or Codex you already use.</p>
<p align="center"><a href="README.es.md">Español</a> · <a href="../../releases/latest">Download</a> · <a href="docs/GUIDE.md">Full guide</a></p>

[![Octus draws a cat on a bicycle in Paint, then adds a purple top hat](docs/images/demo.gif)](docs/octus-demo.mp4)

<p align="center"><sub>Real drawing by Octus with Claude Code. Requests were typed for this recording, waits are cut and the first drawing plays at 2×.</sub></p>

## What you can say

| Say | What happens |
| --- | --- |
| “Open Paint” | Opens it directly. No AI call. |
| “Scroll down”, “undo that”, “next tab” | A small, fast model picks the command. Your Claude or Codex plan isn't used. |
| “Open Paint and draw a cat on a bicycle” | Claude or Codex draws it, stroke by stroke, with your mouse. |
| “Where is the print button?” | Circles it on your screen and waits for you to press it. |
| “Knight to f3” | Plays the move on the chess board in front of you. |
| “Stop” | Stops. So does moving the mouse or pressing a key. |

## Install on Windows

You need Windows 10 or 11 (64-bit) and a microphone. You don't need administrator access.

**1. Download.** Get `Octus-windows-x64.zip` from [Releases](../../releases/latest) and extract it. The app isn't signed yet, so Windows may show a SmartScreen warning. Choose **More info → Run anyway** if you trust it, or [build it yourself](#build-from-source).

**2. Add two keys.** Open `Octus.exe`. The first time, it takes you to **Connections**. Both keys are for paid services billed by use.

| Key | Used for | Get it |
| --- | --- | --- |
| Soniox | Turning speech into text | [console.soniox.com](https://console.soniox.com) |
| OpenRouter | Choosing simple commands quickly | [openrouter.ai/keys](https://openrouter.ai/keys) |

Paste each key in its field and press **Save**. Octus checks that it works and encrypts it for your Windows account.

![Setup screen with fields for the Soniox and OpenRouter keys](docs/images/setup.png)

**3. Connect Claude Code or Codex.** You only need one. Run its commands in PowerShell:

| | Claude Code | Codex |
| --- | --- | --- |
| Install | `irm https://claude.ai/install.ps1 \| iex` | `npm install -g @openai/codex` |
| Sign in | `claude auth login` | `codex login` |
| Account | Claude plan or Anthropic API key | ChatGPT plan |

**4. Check.** In **Connections**, choose your assistant and press **Check connections**. You should see “Signed in with Claude plan” or “Signed in to Codex with ChatGPT”.

**5. Talk.** Press **Start listening** and say “Open Calculator”. Press **F8** to mute.

### If something doesn't work

- **Claude Code isn't found:** Octus looks for the official installer and npm versions. Install it one of those ways.
- **You have an Anthropic or OpenAI API key set:** Octus ignores it, so you aren't billed by surprise. To use an Anthropic key, turn on **Use an Anthropic API key** in **Connections** and paste it there. You can then skip `claude auth login`.
- **A key is wrong:** press **Change key** in **Connections** and paste it again.

## How it works

![How a spoken request reaches Windows: directly, through Jev, or through Claude Code or Codex and a safety check](docs/images/how-it-works.png)

Each request takes the cheapest route that can handle all of it. The large model is only used when nothing simpler fits.

- **Reads controls, not just pixels.** Octus uses the Windows accessibility tree to find buttons, lists and fields by name. Pictures are a fallback, and needed for drawing.
- **The model proposes, the app decides.** Claude Code and Codex run with their tools turned off. They suggest one step, and Octus checks it before doing it.
- **You can always interrupt.** Moving the mouse, pressing a key or saying “stop” cancels the task.
- **Small and native.** C# 9, WPF and .NET Framework 4.8, with no third-party packages. The app is a single file under 1 MB.
- **Tested.** The build runs 385 offline and interface checks.

In a small test, the median time from the end of speech to the first action was 475 ms. That was 10 runs with generated speech in File Explorer, so expect real use to vary.

| Folder | Contents |
| --- | --- |
| [`src/Core`](src/Core) | Command routing, planning, safety rules, drawing and chess |
| [`src/Windows`](src/Windows) | UI Automation, input, microphone and screen capture |
| [`src/Providers`](src/Providers) | Claude Code, Codex, Soniox, Whisper and Jev |
| [`src/App`](src/App) | Dashboard, on-screen marks and setup |
| [`tests`](tests) | Offline checks and opt-in live tests |

## Before you use it

This is an early prototype. File Explorer and the practice window are the most tested. Other apps are newer and may fail.

- **Your voice:** while listening is on, Soniox receives all microphone audio, including other people nearby.
- **Your screen:** the assistant receives text from the window in front and sometimes a picture of it. You can turn pictures off.
- **Confirmations:** Octus asks before it sends, buys or deletes, judging by button names, so it can miss one. File changes in File Explorer start turned off.
- **Off limits:** password fields, password managers, terminals and administrator windows.

Details are in [Providers and privacy](docs/GUIDE.md#providers-and-privacy).

## Build from source

Install Visual Studio Build Tools 2019 16.11 or newer with Roslyn, then run:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test -UI
```

The app is written to `bin\Octus.exe`. There are no packages to restore.

## License

[MIT](LICENSE) © [Hector Espino](https://github.com/juniorspy). Octus is an independent project, not affiliated with Octus Intelligence, Anthropic, OpenAI, Soniox or OpenRouter.
