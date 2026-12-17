# Octus guide

Reference for every feature. To install, start with the [README](../README.md).

## Run

1. Open `Octus.exe` from the extracted ZIP, or `bin\Octus.exe` if you built it. Leave the dashboard open.
2. Choose **Open practice**. Click **Try it** to test “Select Downloads” on sample rows. Typed practice uses Jev through OpenRouter.
3. Choose **Start listening**. Focus a File Explorer window or the practice folder and speak normally. A pause ends the request. Press **F8** to mute or listen again. To use push-to-talk instead, turn off **Hands-free listening** in Connections, then hold **F8** while you speak. Allow a few seconds for the first accessibility subscription to a new window.
4. Try “Scroll down”, “Selecciona Imágenes”, “Focus search” or “Open Downloads”. Multi-step practice example “Select Downloads, then scroll to the bottom of the list.”
5. Move the mouse or press a key to interrupt. Double-tap **Esc** to pause. Say “stop” or “detente” to stop a running task, or to mute when nothing is running. In hands-free mode the microphone stays open until you mute it, stop listening, lock Windows or quit. It never starts by itself when the app opens.

**File changes start disabled.** Leave them off for initial testing. If enabled in Connections, new folder creation uses a countdown. “Delete the selected item” requires an available Explorer Delete button, one selected item, and clicked confirmation. A delete can be permanent. File-changing paths have only been tested in simulation. No elevated windows or secure desktop support.

## Use Codex or Claude Code

In **Connections → Assistant**, choose **Codex** to use your ChatGPT sign-in, or **Claude Code** to use your Claude plan. Octus saves this choice. Existing installations start with Claude Code. Switching stops the current task, empties the queue and clears recent context. A failed request stays with the chosen provider.

- **Codex** requires the [Codex CLI](https://developers.openai.com/codex/cli/). If needed, install it with `npm install -g @openai/codex`. Click **Sign in with ChatGPT** if shown, or run `codex login` in a terminal. Choose **Check connections** to verify. This integration requires a ChatGPT login and ignores API keys.
- **Claude Code** uses `claude auth login`, or an Anthropic API key if you turn that on in Connections and paste one. Only the key saved there is used. A key set in Windows is ignored. You only need the CLI for the assistant you choose.
- The assistant handles open requests, multi-step plans, pictures, drawing, guidance and chessboard identification. Speech recognition and Jev keep their own settings. Try “Select Downloads, then scroll to the bottom of the list” in practice with **Plan multi-step tasks** enabled.

## Simple commands and plan usage

With **Open requests in any app** enabled, try “Open Paint”, “open browser Chrome” or “Abre Paint” outside practice. When the whole phrase just opens an app, Octus matches it on this PC, without Jev, Claude, Codex or a screenshot. The result shows **Local**. For other requests Octus asks Jev one question, whether an available command does all of it (OpenRouter key needed). If so, Octus runs it and the result shows **Jev**. Claude or Codex is used only when no command fits. Speech recognition and Jev on OpenRouter still have their own usage.

- Try “Open Calculator”, “Switch to Paint”, “Scroll down” or “Haz clic en Inicio”. Octus needs a single matching installed app, open window or visible control for named actions. File Explorer keeps its own commands.
- Free phrasing works too: “quiero usar Paint”, “baja un poco”, “undo that”, “copia esto”, “next tab”, “go back a page”. Available commands are opening or switching to a named app, opening common sites such as YouTube or Gmail, scrolling, and harmless shortcuts (undo, redo, copy, select all, find, new tab, change tab, back, forward, Escape). Shortcuts are not used in File Explorer.
- Saving, closing, pasting, typing, searching and requests with several steps still go to the assistant.
- “Open cal” means Calculator. If Word, Excel or PowerPoint isn’t installed, its free web version opens in the default browser. If another common app is missing, or two apps share the name, Octus says so instead of asking the assistant to guess.
- In hands-free mode, a phrase that only opens an app skips the background speech check, so “open Chrome” said to someone else in the room also opens it. Other commands use the same Jev decision that filters background speech. With push-to-talk, hold **F8** and finish speaking before releasing it.
- “Open Paint and draw a cat” goes to the selected assistant as one request. The assistant can also take over when Jev is unavailable, the choice is uncertain or the target cannot be matched. Octus stops if a shortcut fails after dispatch, so the assistant won't repeat it.

## Open requests

With **Open requests in any app** on in Connections (the default), say what you want in any window, such as “Abre el Bloc de notas y escribe una lista de la compra”. The assistant suggests one step at a time: open an app or https address, switch window, click, open, type, press a key or scroll. Octus checks each step and carries it out. In File Explorer, Jev tries simple commands first and the assistant takes what it can't match.

- Most navigation and typing runs directly. Saving, closing and similar steps show a 3 second countdown. Controls that look like sending, publishing, buying, installing or deleting need a click on **Yes, do it**. These checks use control names and keys in English and Spanish, so a control with a misleading name or another language can be misjudged. The assistant can ask for more confirmation but not less.
- **Do everything without asking me** in Connections removes every countdown and confirmation button, including for sending, buying and deleting. It is off by default and stays on until you turn it off. A misheard phrase, a wrong step or text on a page that misleads the assistant can then do something you can't undo. Moving the mouse, pressing a key or saying “stop” still ends a task. The limits below still apply, and the File changes switch is separate.
- Terminals, Registry Editor, Task Manager, password managers, elevated windows and Octus itself are off limits. Password fields are never read or filled. Programs, scripts and shortcuts inside folders are not opened.
- File changes in File Explorer still need the switch in Connections. That switch does not cover other apps, such as a Save dialog.
- The assistant receives your words, the text and field contents of the window in front, and the titles of other open windows. If an app name isn't found, it also receives the list of installed apps. Window pictures are covered below. Turn the option off to return to File Explorer only.
- Apps that expose little accessibility information may not work. Games and video are too fast for this.

## Seeing and drawing

Say “Abre Paint y dibuja un gato en bicicleta”. The assistant writes the drawing as pen strokes and Octus draws each one with the mouse while the rest is still being written. Ask for changes afterwards, such as “ponle un sombrero morado”.

- Chess moves in hands-free mode, such as “e2 to e4”, “knight to f3”, “caballo a f3” or “castle”, are played without Jev, the assistant or a confirmation. The board in the front window is found and read on this PC, for the side at the bottom. Afterwards Octus checks that the piece moved. The assistant takes over if the board can't be read, the move doesn't fit, the piece didn't move, or a pawn reaches the last row. If a game is already under way when you start, the assistant gets one picture of the board to name the pieces.
- The assistant gets a picture of the window in front in drawing apps, and in other apps only when it asks for one. After it asks, every step and request in that same site or app includes a picture until 5 minutes pass without using it. This keeps board games quick. In Paint the picture covers just the visible canvas. No picture is taken while a password field is detected, or of apps that are off limits. Turn off **Share window pictures** in Connections to stop all of this, which also turns off drawing.
- The pen stays inside the canvas. Between strokes it can press listed colours and tools, but nothing that looks like sending, buying or deleting. Dragging in an app that is not a known drawing app shows a 3 second countdown.
- The assistant can click a position in a picture. If no listed control is there, you have to click **Yes, do it** first, except on Paint's canvas.
- Moving the mouse, pressing a key or saying “stop” ends the drawing. What was drawn stays, and Ctrl+Z undoes it in Paint. A correction spoken while it draws is applied after the current drawing.
- Only Paint has been tested. Drawings are not saved unless you ask.

## Being shown how

Ask “¿dónde está el botón de imprimir?” or “enséñame a guardar esto”. Instead of doing it, Octus circles the control, adds an arrow and says what to press in large letters. In a lesson it waits for you to do the step, checks the screen and shows the next one.

- Marks and drawings look as if made by hand with a marker. The words in labels stay in a plain, large font.
- Marks sit on a layer above the screen that clicks pass through. Only you press things. You can use the mouse and keyboard freely during a lesson.
- Say “ya”, “no lo encuentro” or “hazlo tú”. After you ask it to do a step, the usual rule returns: moving the mouse stops it.
- A lesson ends when the task is done, after three minutes without activity on one step, after 20 minutes since the last instruction, or when you say “stop” or press Esc.
- “Escribe en la pantalla Feliz cumpleaños” writes or draws over any app. It disappears after a minute, with Esc, or when you ask. It is not saved and does not appear in screenshots or screen sharing.
- It can point at the taskbar, including the Start button, and at desktop icons when the desktop is in front. It doesn't press them. Windows keeps the open Start menu above all marks, so there the steps are explained in a message beside it. The assistant receives the names on the taskbar and, when the desktop is in front, the icon names. Tray icon names are shortened, so it doesn't get your network name.
- The assistant is told to warn people instead of guiding them when a page or caller asks for passwords, codes, payments or remote access, but it can miss a scam.

## Talking while it works

In hands-free mode you can keep talking during a task. Jev sorts what it hears:

- A separate request joins the queue (up to 8) and runs when the current task ends.
- A correction or extra detail, such as “no, mejor café”, goes to the assistant as part of the current task. A step chosen before the correction is dropped. During a simple File Explorer command, it joins the queue instead.
- “Stop” or “detente” ends the task and empties the queue. So does moving the mouse or pressing a key while a task runs.
- Talk that isn't for the PC is ignored.

## Providers and privacy

- Enter your Soniox and OpenRouter keys in **Connections**. Octus checks each key with its provider and stores it with Windows user encryption under `%LOCALAPPDATA%\Octus`. Set-Key.ps1 does the same from a terminal, without the check. You can instead set the Windows user variables `SONIOX_API_KEY` and `OPENROUTER_API_KEY`. Windows environment variables are visible to processes running as that user. Never put their values in the project. A key saved in Octus takes precedence over a variable.
- In hands-free mode, one Soniox stream stays open while listening is on and receives all microphone audio, including silence and other people. In December 2026 Soniox listed about $0.12 per hour of real-time speech, and roughly half that for silence. Turn off **Keep one Soniox stream open** to check for speech on this PC first and stream only while someone speaks. With hands-free off, Soniox receives push-to-talk audio only.
- Jev receives the text of everything heard, plus the current task and up to three recent requests with their results. It decides whether you were talking to the PC. It can be wrong in both directions, so press F8 to mute during calls and private conversations.
- Optional Local Whisper needs Python 3.11+, faster-whisper and a cached Systran/faster-whisper-small model. No model downloads are initiated. Local speech still uses hosted Jev for decisions.
- Jev 1.14 on OpenRouter receives command text and ranked controls, which may include personal filenames. The fast path keeps images local. Local OCR needs Windows language support and a selectable accessibility row. Experimental Jev Box runs only on a generated test image in the test harness.
- The selected assistant receives the task and filtered controls for planning. Octus validates the streamed subgoals. Codex uses an ephemeral, read-only app-server thread, with shell access, web search, plugins and apps disabled. Octus sends pictures inline. The CLI manages its own sign-in. Simple Explorer commands can run with Jev alone.
- The session transcript is shown in memory. Metrics, preferences and encrypted trajectory files are under `%LOCALAPPDATA%\Octus`. Metrics exclude command text, audio, paths and screenshots. Use the menu on a recent command to flag an incorrect result. Turn off remembered tasks in Connections to disable cache use.
- Hosted tests and normal use consume provider usage. Check Connections for local keys and the selected assistant’s sign-in.

## Build from source

Run in Windows PowerShell at the project root with Visual Studio Build Tools 2019 16.11 or newer including Roslyn and .NET Framework 4.8 installed. No package restore is needed. The portable binary does not need Build Tools.

```powershell
.\build.ps1 -Test -UI -Publish
```

Additional opt-in switches are available for real services. -Live sends English synthetic speech and English/Spanish decisions. -Bench runs a generated audio benchmark against an isolated Windows list. -Explorer opens a temporary sample folder, selects generated items, scrolls and cleans up only the test folder. -Spanish generates three short Spanish clips with Soniox, then streams them through transcription, Jev and UI Automation. -Planner tests sign-in and streaming. Add `-Codex` to run any assistant tests with Codex. `-TestOnly -Codex` checks the installed CLI and runs offline tests without sending a prompt. -Task runs a two-step task and verified replay. -Vision compares OCR and Jev Box on a generated list. -LocalSpeech checks the optional Python model. -Open sends a sample form and Calculator to the selected assistant, and takes the foreground for about 30 seconds.

For the single-command route, `-TestOnly -Commands` runs five sample phrases, three of them through Jev, sorts 40 freely worded requests with Jev, and checks the installed Paint entry while intercepting desktop actions. `-TestOnly -Apps` matches sample phrases to the installed apps without opening anything or using the network. `-TestOnly -Paint` opens Paint for real with no Jev call, skips an existing Paint session and closes only the newly opened blank test window. None of these tests use Claude or Codex.

## Status

This is an unsigned prototype. File Explorer and the practice list are the most tested targets. Open requests in other apps are new and have had little testing. The app cannot issue shell commands from speech. The signed installer, privileged helper, updater and macOS backend remain future work.
