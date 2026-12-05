# Veyra (capture card)

Plays a console through [Veyra](https://github.com/Likely7/Veyra-NRVideo) (capture card player with
frame generation and upscaling) in an OpenStreamMS session, **with the card's sound**.

Every OpenStreamMS session is a Remote Desktop session, and a Remote Desktop session only sees its
own "Remote Audio": the capture card's video works there, but its audio input doesn't exist, so
Veyra shows the picture with no sound. This extension brings that audio in:

```
capture card ──audio──► OsmsVeyraAudio service (SYSTEM, session 0, sees the card's input)
                              │ \\.\pipe\osms-veyra-audio
                              ▼
                        osms-veyra.exe in the session ──► "Remote Audio" ──► Sunshine ──► Moonlight
```

- **Moonlight app "Veyra"**: opens Veyra in that session and plays the card's audio there. When
  Veyra closes, the app ends and Moonlight goes back to the list.
- **Veyra opened by hand** inside a session also gets the audio: a player started with each
  session (and seat) waits for Veyra and plays the audio while it's open.
- The PC's own desktop isn't touched: there Veyra hears the card by itself.

## Requirements

- Veyra installed for each session's Windows user (it installs per user, in
  `%LOCALAPPDATA%\Programs\Veyra (…)`), with the capture card selected once.
- Only one session at a time can use the card. Close Veyra elsewhere (also on the PC's desktop)
  before opening it in another session.
- In Veyra, leave the audio input as it is: in the session there is none, and the extension plays
  the card's audio itself. Veyra's volume slider doesn't change it.

## How the card's audio input is found

1. `device=` in `config.txt`, if set (part of the name, or the endpoint id).
2. The capture device Veyra uses (`captureDeviceName` in its preferences): USB cards name their
   audio input after it, e.g. *Digital Audio Interface (UGREEN 25773)*.
3. The audio input that belongs to the same physical device as a video capture device.

## Settings

`%ProgramData%\OpenStreamMS\extensions\veyra\config.txt` (administrators), applied the next time
Veyra opens:

| Key | Meaning |
|---|---|
| `device=` | Part of the name, or the id, of the card's audio input. |
| `delayMs=` | Extra audio delay, 0–1000 ms, if the sound runs ahead of Veyra's picture. |
| `veyra=` | Full path of `Veyra.exe`, when it isn't in a usual place. |

## Troubleshooting

- Service log: `%ProgramData%\OpenStreamMS\extensions\veyra\logs\service.log` (which session asked,
  which input it captures, and the list of inputs when none matched).
- Session log: `%TEMP%\osms-veyra.log` of the session's user.
- `osms-veyra.exe test 15` (in `extensions\veyra\bin`), run inside a session, plays the card's
  audio there for 15 s without Veyra and writes what it got to `%TEMP%\osms-veyra.log`.

## Notes

- Audio path: shared-mode WASAPI capture (the card's own format, usually 48 kHz float) → named pipe
  → shared-mode WASAPI playback with Windows' sample rate conversion. About 40 ms of buffering; the
  card's clock and the session's drift apart slowly, which costs a short gap or skip every few
  minutes at worst.
- `osms-veyra.exe` is built on install from `src/OsmsVeyra.cs` with the C# compiler that comes with
  Windows (.NET Framework 4), so the package carries no binaries.
