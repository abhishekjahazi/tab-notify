# Tab Notify

Desktop notifications for Claude Code on Windows, in a terminal style.

- A card pops up in the bottom-right corner when Claude needs approval, asks a question, hits an error, or finishes.
- Each card shows the Windows Terminal tab and folder it came from.
- No card is shown for the tab you are currently looking at.
- The Windows Terminal tab shows a spinner while Claude works and turns yellow while it waits for you. The spinner also stops when you press Esc to interrupt Claude.
- Click a card to jump straight to the tab it came from, even if you renamed the tab or have several Windows Terminal windows.
- Cards that need you stay until you act, and close by themselves once you answer in the terminal. Cards that only tell you something close after 7 seconds; hovering pauses them.
- No duplicates: reminders for something that already has a card are dropped, and so is the same event arriving twice.

## Requirements

- Windows 10 or 11 (64-bit). The .NET Framework 4.8 it needs is already part of Windows.
- Claude Code.
- Windows Terminal is recommended. Tab names and the tab spinner rely on it; cards still work without it.

## Install

1. In Claude Code, run:

   ```
   /plugin marketplace add abhishekjahazi/tab-notify
   /plugin install tab-notify@tab-notify
   ```

2. Restart Claude Code.
3. Recommended: add this line to `%USERPROFILE%\.claude\settings.json`, so Claude Code's own tab progress bar doesn't fight the spinner:

   ```json
   "terminalProgressBarEnabled": false
   ```

**Without GitHub access:** download this repository as a ZIP (green **Code** button → **Download ZIP**), unzip it, for example to `C:\Tools\tab-notify`, and use that folder in step 1 instead: `/plugin marketplace add C:\Tools\tab-notify`.

**Update later:** `/plugin marketplace update tab-notify`

## Try it

Run `plugins	ab-notify\bin\ClaudeNotify.exe --demo`. It shows one card of each type.

## Options

Set these as Windows environment variables, then restart Claude Code.

| Variable | Effect |
|---|---|
| `CLAUDE_NOTIFY_ALWAYS=1` | Show cards even for the tab you are looking at |
| `CLAUDE_NOTIFY_SUBAGENTS=0` | Don't show a card when a sub-agent finishes |

## Troubleshooting

- **No cards at all.** Check the log at `%LOCALAPPDATA%\ClaudeNotify\notify.log`. Every event is written there, along with the reason when a card was skipped.
- **Cards don't show while you're on a tab.** That is on purpose; you're already looking at it.
- **Antivirus or SmartScreen blocks the .exe files.** They are not code-signed. You can rebuild them from source: run `plugins	ab-notify\src\build.cmd`. It uses the C# compiler that comes with Windows.
- **Two cards for every event.** You also have the same hooks in `%USERPROFILE%\.claude\settings.json`. Remove the `ClaudeNotify.exe` and `ClaudeTab.exe` entries there.

## Uninstall

```
/plugin uninstall tab-notify@tab-notify
```
