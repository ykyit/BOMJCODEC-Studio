# BOMJCODEC Studio

Windows desktop recorder prototype.

## Features in this update
- Desktop capture through FFmpeg `gdigrab` at 60 FPS.
- Microphone capture through Windows WASAPI.
- System playback capture through WASAPI loopback.
- Audio is mixed to 48 kHz stereo PCM and piped into FFmpeg.
- GitHub Actions downloads FFmpeg and includes `ffmpeg.exe` in the build artifact.

## Build
Push to `main` or run the workflow manually in GitHub Actions. Download the `BOMJCODEC-Studio-Windows-x64` artifact, extract it, and run `BOMJCODEC.Studio.exe`.

## Notes
- This is an early recording milestone. Live preview, per-source volume controls, GPU encoding, game/window capture, and multi-track audio are not implemented yet.
- System audio uses WASAPI loopback for the selected playback endpoint. Windows documents loopback capture as capture of the audio stream played by a render endpoint: https://learn.microsoft.com/en-us/windows/win32/coreaudio/loopback-recording
- FFmpeg is downloaded during CI from Gyan's Windows builds. FFmpeg licensing and redistribution details: https://ffmpeg.org/legal.html
