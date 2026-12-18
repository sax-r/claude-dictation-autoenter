# AutoEnter for Claude dictation (Windows)

Hold **Right Ctrl**, speak, release, and your message is **sent automatically**. No more reaching for Enter after every dictation.

AutoEnter is a tiny Windows tray app (one ~16 KB exe, no install, no dependencies beyond .NET Framework 4, which ships with Windows) that presses Enter for you right after Claude's dictation inserts the text.

## Setup

1. **Turn on Claude's "dictate anywhere"**: in the Claude desktop app open **Settings → Beta features** and enable dictation anywhere (push-to-talk on **Right Ctrl**).
2. **Run AutoEnter**: download `AutoEnter.exe` from [Releases](../../releases) or build it yourself (see below) and start it. A green ↵ icon appears in the system tray.
3. **Dictate**: hold Right Ctrl, speak, release. About 1–2 s later Claude inserts the text and AutoEnter sends it.

To start it with Windows: press `Win+R`, type `shell:startup`, and put a shortcut to `AutoEnter.exe` in that folder.

Honestly, Claude's dictation is accurate enough that you usually don't need to check the text before it goes out. If you do want to check it, see below.

## How it works

- It only reacts when you hold **Right Ctrl on its own** for at least 0.3 s and release it. Right Ctrl shortcuts and normal Ctrl+V pastes are ignored.
- **Ctrl+Shift dictation = no Enter.** If Shift (or Alt, Win, Left Ctrl) is held together with Right Ctrl, the text is only inserted, so you can review or edit it before sending.
- After the release it watches the focused text field (via Windows UI Automation) for up to 6 s. When the text changes and stays stable for 250 ms, it presses Enter. If the field still contains the text afterwards, it retries up to 4 times.
- It works wherever Claude's dictation inserts text: the Claude app, a browser and so on. **Careful:** in chat apps where Enter sends (LinkedIn, Slack…), that message gets sent too.

## Cancel / turn off

- **Press any key** after releasing Right Ctrl and before the text appears, and no Enter is sent.
- **Left-click the tray icon** to toggle on/off (grey = off). Right-click → *Exit* to quit.
- If you switch to another window in the meantime, no Enter is sent.

## Build from source

No Visual Studio needed; it uses the C# compiler that ships with Windows:

```
build.cmd
```

This produces `AutoEnter.exe` next to the source. The whole program is one file, [`AutoEnter.cs`](AutoEnter.cs), so feel free to read it before running it.

## Notes

- **Antivirus / SmartScreen:** the app uses a low-level keyboard hook (to see Right Ctrl), and the exe is unsigned. Windows may warn about it. If you prefer, build it from source.
- **Privacy:** nothing is sent anywhere and nothing is stored. Optional debug logging (create an empty file `log.on` next to the exe) writes key events and the first 40 characters of the field to `auto-enter.log`. Leave it off unless you're debugging.
- **Depends on a beta feature:** if Anthropic changes how dictation inserts text, or adds auto-send itself, this may stop working or become unnecessary.

---

**PL w skrócie:** włącz w Claude (Ustawienia → Beta) dyktowanie wszędzie na prawym Ctrl, uruchom `AutoEnter.exe`, trzymaj prawy Ctrl, mów, puść, a wiadomość wyśle się sama. Dowolny klawisz przed wklejeniem anuluje wysłanie, a kliknięcie ikony przy zegarku włącza i wyłącza program.

## License

MIT
