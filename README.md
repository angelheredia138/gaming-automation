# Gaming Automation

A small Windows tray app that automates the routine stuff before and during gaming:

- **OBS** starts at login, minimized to the tray, **replay buffer already running**, as admin, with no UAC prompt.
- **Pulsar mouse polling rate** switches to **4000 Hz (or 2000 Hz) when a game starts** and back to **1000 Hz when it closes**, plus a hotkey to toggle it.
- **OBS scenes switch by themselves**: game scene while a game is in front, a desktop scene (with desktop audio on) when you're on the desktop or alt-tabbed.
- **Audio cues** instead of popups mid-game: clip-saved ding, scene-switch chime, low-battery and problem tones.
- **Clips named by voice**: say a name after the clip ding and the file is renamed to it. Discord mutes you meanwhile.
- **Clips on the PC Hub**: a toast with the clip's thumbnail and name, and a Clips sheet to star, rename again or undo a name.
- **Watchdogs** for the things that silently break: OBS crashing (restarted automatically), ExitLag not signed in, OBS not hearing the mic, a clip that didn't finish saving, mouse battery low.

It never takes focus or draws over a fullscreen game. Everything is one ~50 KB exe built from a single C# file with the compiler that ships with Windows. There's nothing to install and no runtime to download.

> Built in one long session with Claude (Claude Code), starting from "I always do these steps by hand when I game, can we automate it?". The [how it was built](#how-it-was-built) section tells the story.

---

## What it does

| Feature | How it works |
|---|---|
| **OBS at login** | A scheduled task runs `obs64.exe --startreplaybuffer --minimize-to-tray --disable-shutdown-check` with *highest privileges*. That's how OBS runs as admin without a UAC prompt, and admin mode gives OBS GPU priority while a game is running. |
| **Game detection** | Every 5 s it checks running processes. A game is any program running from a game library folder (Steam, Epic, Riot, Ubisoft) or listed by name. Helpers like crash reporters, anti-cheat and launchers are ignored, and so are non-games inside those folders (Wallpaper Engine, for example). Games are detected as soon as the process starts, before the window appears. |
| **Mouse 4K / 1K** | It talks straight to the Pulsar receiver over USB HID, using the same commands the official Pulsar app sends. See [`docs/PULSAR-PROTOCOL.md`](docs/PULSAR-PROTOCOL.md). Every change is read back from the mouse to confirm it. |
| **Game polling rate** | Tray menu → *Game polling rate* → **2000 Hz** or **4000 Hz** picks the in-game rate. *Switch polling rate when a game starts* turns the automatic switch off entirely. Both are saved to `GamingAutomation.ini`, like the scene-switching and mic-check check marks. |
| **Hotkey** | `Ctrl+Alt+P` toggles 1000 Hz ↔ the game rate from anywhere, including in games. Tip: in the Pulsar app, bind a mouse button to that key combo to get a 2-rate polling button. The mouse's own polling button cycles through every rate (250 to 8000). |
| **Sleeping mouse** | If the mouse is asleep, a hotkey press is **cancelled** (low tone) rather than queued, so presses can't flood in when it wakes. Automatic game start/stop changes retry until the mouse wakes (they set a fixed rate, so retrying is harmless). |
| **Battery** | It reads the battery level and charging state from the mouse every 30 s. Warns at 20 % and 10 % unless charging. |
| **OBS scenes** | Over OBS's built-in websocket: game window in front → your game scene, *Desktop Audio* muted. Anything else → **Desktop** scene (main-monitor capture via Windows Graphics Capture, created automatically), *Desktop Audio* on. Going back to the desktop has to hold for 1.5 s, so quick alt-tabs don't flicker. When a game's window comes to the front, the *Game Capture* source is pointed at that game (capture specific window, matched by exe). OBS's "any fullscreen application" mode misses borderless-fullscreen games like Deadlock. |
| **Game launch safety** | While a game and its anti-cheat start up, the app keeps out of the way. OBS goes to the game scene the moment the game process appears, so screen capture is off before the game sets up its display. The mouse switch waits 20 s. Alt-tab desktop switching and the mic check start once the game is *ready*: its window has been in front for 10 s in a row (or 2 min after launch if you never tab in). (Added after a full-system freeze at a VALORANT launch; see below.) |
| **Clip ding** | It watches OBS's recording folder. A new `Replay…` file means OBS started saving: **ding**. If the file never finishes or ends up empty: low tone. |
| **Clip naming by voice** | Right after the clip ding, the app records your mic (OBS's mic device) for a few seconds. Say a name, optionally ending with "period"; when you pause (~1 s), [whisper.cpp](https://github.com/ggml-org/whisper.cpp) turns it into text on the CPU at below-normal priority (about 1.5 s). Once OBS has finished writing the clip, it's renamed `Replay <date> - <name>.mp4`; `ClipNameReadBack=true` has Windows' voice read the name back (off here: the PC Hub toast shows it). Say nothing within 3 s and the clip keeps its name; say "cancel" and the clip is deleted (to the Recycle Bin) and drops off the PC Hub. While it listens, the [PC Hub](https://github.com/angelheredia138/pc-hub) agent self-mutes you in Discord, only if you're in a call and weren't muted already, and unmutes you after. Without the agent, Discord isn't touched. In-game voice chat (VALORANT's own) isn't muted. `ClipNameWords=` lists words whisper should expect (agents, maps, weapons). |
| **Clips on the PC Hub** | With the [PC Hub](https://github.com/angelheredia138/pc-hub) agent running, the app keeps a link to it open and shares its newest 20 clips. The hub shows a toast as you clip ("Say a name…" with a countdown, then the thumbnail and the name it heard, with **Retry** and **Undo**), and a Clips sheet with every recent clip. **Star** moves the clip into a `Starred` folder inside the clip folder (unstar moves it back); **Retry** listens again (ding, Discord mute) and renames from the original name; **Undo** puts the original `Replay <date>.mp4` back. `ClipsOnHub=false` turns the link off. |
| **Mic watchdog** | Fixes a known OBS quirk: the mic is selected but OBS receives nothing until you switch the device to *Default* and back. The app compares Windows' mic level with OBS's mic meter. If Windows hears the mic but OBS reads exactly zero for ~4 s, it does that Default-and-back switch for you, and warns if that doesn't help. A deliberately muted mic (in OBS, in Windows, or on the mic itself) reads zero in Windows too, so it never warns. |
| **ExitLag** | Checks that ExitLag is running and has a saved login: it looks for a token entry in ExitLag's local database and never reads its value. If you're signed out, you get a warning tone. |
| **ExitLag route restart** | ExitLag has a built-in *"Shortcut to restart all connections"* (Settings → General, internally "Tunnel Kick"). It closes the game's connections so they reconnect over fresh routes. Set it to e.g. **F8** and press it in game. The app reads that key from ExitLag's settings and plays a chime when you press it; the tray menu item presses it for you from the desktop. The app never presses it during play, because Windows blocks a program from pressing keys into an admin-level game. |

### Tray icon

`1K` / `2K` / `4K` shows the current polling rate. **Green** = a game is running. **Red dot** = ExitLag problem. **Orange bar** = mouse battery low.
Right-click for status (game, mouse, battery, ExitLag, OBS scene, mic) and toggles. Double-click also opens the menu.

### Sounds

| Sound | Meaning |
|---|---|
| Rising two notes / falling two notes | Switched to the game rate / 1000 Hz |
| Single low tone | Mouse asleep, nothing changed / a clip didn't finish saving |
| Bright bell | OBS started saving a clip |
| Three quick rising notes / three quick falling notes | OBS switched desktop → game scene / game → desktop scene |
| Two even beeps | Mouse battery low |
| Three falling notes | ExitLag not signed in / not running |
| Two falling notes | OBS isn't hearing your mic (even after the automatic reset) |
| Two quick alternating notes, twice | ExitLag restart key pressed: routes restarting |
| Two quick high notes (then a voice reading the name, with `ClipNameReadBack=true`) | A clip name was heard, Discord is unmuted, the clip is being renamed |
| Single low tone after a clip name | The name couldn't be used (whisper heard nothing usable), you said "cancel" (the clip is deleted), or the rename or delete failed |

### Popups

Small, click-through, and **can't take focus**. They're never shown while something fullscreen is in front: in-game you only hear the sound, and important messages wait until you're back on the desktop. Windows' own notifications aren't used.

---

## Setting up on a (new) PC

Requirements: Windows 10/11 (the .NET Framework 4.8 it uses is built in), OBS Studio 28+, optionally a Pulsar mouse and ExitLag.

1. Install OBS. In **Settings → Output → Replay Buffer**, enable it and set a save hotkey.
2. Get this repo onto the PC (`git clone`, or *Code → Download ZIP* and unzip it somewhere permanent, e.g. `C:\Users\<you>\GamingAutomation`).
3. Close OBS, then run:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\Install.ps1
   ```
   Approve the one admin prompt. It builds the exe, creates both startup tasks, turns on OBS's websocket, and starts the tray app. If OBS lives somewhere unusual, add `-ObsPath "D:\path\to\obs64.exe"`.
4. Edit `GamingAutomation.ini` to match your games, scene names and hotkey. Then use tray icon → **Restart (reload settings)**.
5. Optional, for naming clips by voice: from the [whisper.cpp releases](https://github.com/ggml-org/whisper.cpp/releases), unzip `whisper-bin-x64.zip` into `tools\whisper\bin` (so `tools\whisper\bin\Release\whisper-cli.exe` exists), and put [`ggml-base.en.bin`](https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en.bin) (~150 MB) in `tools\whisper\models`. Without them, clip naming switches itself off. To mute Discord while you name a clip, install the [PC Hub](https://github.com/angelheredia138/pc-hub) agent.

If Windows Firewall asks whether OBS may use the network when its websocket starts, you can click **Cancel**. The tray app connects from the same PC, which the firewall doesn't block.

To uninstall, delete the two scheduled tasks (`GamingAutomation - OBS`, `GamingAutomation - Tray`) in Task Scheduler, then delete the folder.

## Files

| File | What it is |
|---|---|
| `GamingAutomation.cs` | The whole app (tray UI, game watcher, Pulsar HID protocol, OBS websocket client, mic meter, sounds) |
| `GamingAutomation.ini` | Settings, all commented |
| `Install.ps1` | One-step setup for a new PC (build + tasks + OBS websocket) |
| `build.cmd` | Quick rebuild after editing the code (stops the running app, compiles) |
| `Benchmark.ps1` | A/B FPS test: frame times with the automation's parts on and off (see [Measuring FPS yourself](#measuring-fps-yourself)) |
| `docs/PULSAR-PROTOCOL.md` | The reverse-engineered Pulsar mouse protocol |

## Command-line helpers

```
GamingAutomation.exe polling get | 1000 | 2000 | 4000 | toggle | battery
GamingAutomation.exe micdebug     # 10 s of Windows vs OBS mic levels, side by side
GamingAutomation.exe micreset     # run the mic fix once, then micdebug
GamingAutomation.exe nametest     # ding, listen for a clip name (Discord muted), log what whisper heard; renames nothing
GamingAutomation.exe popuptest    # popup focus test + fullscreen detection test
GamingAutomation.exe gametest     # waits for VALORANT in front, forces 3 popups over it, checks focus is kept
```
Results go to `GamingAutomation.log` next to the exe.

## Performance (measured)

On an i5-13400F / RTX 4060:

| | CPU | GPU | RAM |
|---|---|---|---|
| Tray app | ~0.7 % of one core (0.05 % of the CPU) | none | ~60 MB |
| OBS replay buffer, 1080p120, NVENC | small | ~4 % 3D | ~270 MB |

It has no measurable effect on game FPS. The desktop scene's display capture switches itself off while the game scene is live.

OBS encoder settings used: NVENC H.264, CQP 19, **preset P4**, **multipass off**, tune HQ, 2 B-frames. Going from P5 + two-pass to that cut the encoder chip's load from 43 % to 24 % with no visible quality loss.

### Measuring FPS yourself

`Benchmark.ps1` measures the FPS cost in your own games. It uses [Intel PresentMon](https://github.com/GameTechDev/PresentMon/releases) to log every frame (put `PresentMon-<version>-x64.exe` in `tools\` as `PresentMon.exe`; `tools\` isn't in git). It switches the automation's parts on and off while you stay in the game:

| Condition | Tray app | OBS | Polling | Compared with `full`, it shows... |
|---|---|---|---|---|
| `full` | on | on | game rate | (how you normally play) |
| `1k` | on | on | 1000 | the cost of the game polling rate (4000 or 2000 Hz) |
| `no-obs` | on | off | game rate | the cost of OBS's replay buffer |
| `no-tray` | off | on | game rate | the cost of the tray app itself (not in the default set) |
| `off` | off | off | 1000 | the total cost |

1. Start the game and get to a repeatable spot (practice range, a replay, an in-game benchmark).
2. Alt-tab out and run `powershell -ExecutionPolicy Bypass -File .\Benchmark.ps1`. Approve the admin prompt: PresentMon needs admin to see the hotkey in an admin-level game, and closing OBS and the tray app needs it too.
3. Go back into the game. A voice says what's next ("Run 3 of 8: OBS off. Press F10"). Press **F10**, play the same way for 60 s, and a falling beep means the run is done.

The default is 8 runs (no-obs, full, 1k, off, then the same in reverse, so warm-up and heat even out), about 15 minutes in all. At the end, or on Ctrl+C, everything is switched back on. OBS is closed in a way the crash watchdog doesn't restart. The results table marks any difference smaller than the run-to-run spread as `(noise)`.

```powershell
.\Benchmark.ps1 -Conditions full,off -Rounds 3 -Seconds 90   # custom set
.\Benchmark.ps1 -Label test                                  # one capture of the current state, nothing switched
.\Benchmark.ps1 -Report                                      # results of the latest session again (-Session <folder> for older ones)
```
Results (frame-time CSVs and the state of each run) go to `bench\<date>_<game>\`.

## Troubleshooting

- **No tray icon after login:** check Task Scheduler → `GamingAutomation - Tray` → History. (A plain *Run* registry entry was tried first and Windows silently skipped it, hence the scheduled task.)
- **Scene switching / mic check say "not connected":** OBS → Tools → WebSocket Server Settings → *Enable WebSocket server* must be on.
- **Polling changes don't confirm:** the mouse is probably asleep. Move it and try again.
- **OBS says "Missing Encoders: obs_nvenc_h264_tex":** OBS tests NVENC at startup with a helper program on a short timer. Right after login, with everything else starting, that test can time out, and OBS then disables NVENC for the whole session, so the replay buffer can't record. The app reads OBS's log after starting it and automatically restarts OBS (up to 3 tries) if NVENC failed. Tray → **Restart OBS** does the same by hand.
- **OBS crashed / didn't come back:** if OBS exits without closing normally, the app restarts it within ~10 s (log: `OBS crashed`). Quitting OBS yourself from its tray menu leaves it closed, and so does a Windows shutdown. After 3 crashes in 15 minutes it stops restarting and warns you instead. A game whose capture keeps crashing OBS would otherwise loop forever. OBS 33 also shows a "run in Safe Mode?" prompt after any crash, even with `--disable-shutdown-check`, and it stays unloaded until someone clicks (often hidden behind a game). OBS marks each run with a `run_*` file in `%APPDATA%\obs-studio\.sentinel` and deletes it on a clean exit, so the app deletes leftover markers before starting OBS and the prompt never appears.
- **Anything else:** tray → *Open log*.

---

## How it was built

The starting point: *"Detect when a game is open and set my Pulsar mouse to 4K, and when the computer starts, open OBS with the replay buffer on, minimized."*

**OBS** was the easy part: OBS has command-line flags for all of it. The catch was that OBS was set to *run as administrator*, so launching it triggered a UAC prompt. The fix was a scheduled task with *run with highest privileges*: Windows starts those elevated without asking.

**The mouse** was the hard part. The Pulsar software (a Qt app) has no command line, no per-game profiles, and no accessibility tree (it can't even be screenshotted from a script), so it couldn't be automated through its UI. Instead:
1. [Frida](https://frida.re) was attached to the Pulsar app to log its `WriteFile`/`ReadFile` calls to the mouse's HID interface while the polling rate was switched 1000 → 4000 → 1000 by hand.
2. That showed 17-byte reports with a simple `0x55 - sum` checksum. The polling write was `08 07 00 00 00 02 <rate> <0x55-rate> … <chk>`, where rate `0x01` = 1000 Hz and `0x20` = 4000 Hz.
3. Reads only answered after sending the same "driver connected" flag the app sends at startup (`cmd 0x02`), and the tool restores that flag afterwards so it doesn't confuse the Pulsar app.
4. Bugs found the hard way:
   - A timed-out read that's left pending swallows the next reply (fixed by keeping a single outstanding read).
   - The mouse sleeps after idling, so commands sent then are lost. Hotkey presses now cancel instead of queueing.
5. The same capture revealed the battery report (`cmd 0x04`: percent, charging flag, millivolts), which became the low-battery warning.

**ExitLag** already had its own start-minimized task. "Am I actually signed in?" is answered by checking for a saved token row in its local SQLite database (read with Windows' built-in `winsqlite3.dll`, value never touched).

**Popups vs. games:** Windows notifications were turned off on this PC, so the app draws its own: no-activate, click-through windows. A test forced popups over VALORANT and confirmed focus was never taken (3/3). But VALORANT runs in exclusive fullscreen, where nothing can draw over the game, so the final choice was **sounds only in game**, with popups waiting for the desktop. An in-game overlay would need injecting into the game process, and that was ruled out because of anti-cheat (Vanguard).

**Later additions:**
- the clip-saved ding
- OBS scene switching over obs-websocket v5
- the mic watchdog. A side-by-side level measurement showed OBS's meter reports the input **before** filters, so even a noise-gated mic shows its noise floor. That makes "OBS reads exactly zero while Windows hears the mic" a reliable sign it's stuck, without needing you to talk.

**The ExitLag shortcut and admin rights.** ExitLag has no command line or API for reconnecting, but a scan of its program text turned up a built-in "restart all connections" shortcut. The first plan was for the app to press it, which failed: VALORANT runs as admin, and Windows blocks a normal-level program from pressing keys into an admin window, or even seeing keypresses while one is in front. A side-by-side test showed key polling and raw input both saw F8 on the desktop and nothing in game. So the user presses the key themselves, and the tray app runs as admin (like OBS) so it can hear the key and play a confirmation chime.

**Performance was measured at each step.** One regression was caught this way: listing processes 20 times a second cost 7 % of a core, and caching it brought that down to 0.7 %.

**A freeze, and what changed because of it.** The first VALORANT launch after scene switching went in, the whole PC froze (looping audio, hard reset). Windows recorded no crash, no dump and no driver reset. The freeze also wiped the last log line: 46 zeroed bytes, which is exactly the length of `… game detected: VALORANT`. So it hit right as the game process started, while OBS was still on the Desktop scene capturing the screen, and while the mouse switch and the mic stream were running. Which of these caused it couldn't be proven. So the response was to return game launches to the state that had always worked (game scene, no screen capture), keep everything else quiet until the game is up (first a fixed 60 s, then refined to "game window in front for 10 s" because a minute felt too long), move the desktop capture to Windows Graphics Capture, and make the log write-through with a note before every step. If it ever happens again, the log shows exactly what was in progress.

## Disclaimer

Unofficial, not affiliated with Pulsar, OBS or ExitLag. The Pulsar protocol notes come from observing the official app talking to one mouse (a Pulsar wireless mouse on the 8K receiver). Other models may differ. Use at your own risk.
