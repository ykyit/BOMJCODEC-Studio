# BOMJCODEC Studio

Windows desktop recorder prototype.

## This update
- Adds a live desktop preview using Windows screen capture.
- Adds live microphone and system-audio activity meters.
- Saves FFmpeg stderr output to a log file beside the recording.
- Shows FFmpeg exit diagnostics instead of silently returning to idle.
- Downloads FFmpeg during GitHub Actions and packages `ffmpeg.exe` beside the application.

## Build
Push to `main` or run the workflow manually in GitHub Actions. Download the `BOMJCODEC-Studio-Windows-x64` artifact, extract the full artifact contents into one folder, and run `BOMJCODEC.Studio.exe`.

## Notes
- The preview is a desktop thumbnail and may show the application itself.
- The recording pipeline still uses FFmpeg `gdigrab` and a mixed 48 kHz stereo audio pipe.
- Test microphone and system playback separately after installing this build.
