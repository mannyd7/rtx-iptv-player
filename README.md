# RTX IPTV Player & RTX IPTV Lite (Android)

Cross-platform IPTV, Jellyfin, YouTube, and local media player with **synchronized Watch Parties**, **live chat**, **1-click Discord invite links**, **NVIDIA RTX VSR / RTX HDR + AI 60fps** on Windows PC, **mobile GPU 60fps Smooth Motion + GLSL Upscaling + Auto HDR** on Android, and **1-click GitHub Releases OTA updates** on both platforms.

## Downloads (Latest Release)

Grab the latest builds from the **[Releases](https://github.com/mannyd7/rtx-iptv-player/releases/latest)** page:
- **Windows PC (`RtxIptvPlayer-Friends-win-x64.zip`):** Self-contained x64 package — extract and run `RtxIptvPlayer.exe` (no .NET install required).
- **Android Phones & Tablets (`RtxIptvLite-android.apk`):** Sideload directly on Android 8.0+ (ARM64 / ARMv7).

## Highlights

### Windows PC (`IptvPlayer.csproj` — .NET 8 WPF + `libmpv`)
- **NVIDIA RTX Super Resolution (VSR) & RTX Video HDR** zero-copy D3D11 pipeline (with safe GLSL shader / GPU fallback on AMD, Intel, and GTX GPUs).
- **Smooth Motion & AI 60fps (RIFE v4.6)** + GLSL neural upscalers (`FSRCNNX`, `ArtCNN`, `CAS`).
- **Offline Video Enhancer:** Local screen-recording cleanup (4-corner straighten, `vidstab`, GPU denoise, RNNoise audio cleanup, baked RTX VSR + HDR10 export) & YouTube dual-pass enhancer.
- **Jellyfin Client:** Quick Connect & Password login, Direct Play, Continue Watching, progress sync, audio/subtitle switching.
- **Watch Party Host & Guest:** Embedded WebSocket sync + Cloudflare Quick Tunnel Discord invite links (`https://.../join/<CODE>`), optional **Host-defined Room Password** gate, direct HTTP `206` local file streaming for friends, guest Jellyfin & YouTube relay, Host-only default controls, live chat, and fullscreen chat toasts.
- **Zero-Install iPhone / Safari Web Watch Party:** iPhone & web friends open the same Discord link in Safari, enter your Room Password, and join synced playback + live chat with zero sideloading (with automatic Host-side NVENC/FFmpeg Apple HLS transcoding for MKV, YouTube, and Jellyfin).
- **OTA Auto-Updates:** Built-in GitHub Releases updater (Settings drawer).

### Android Lite (`android/` — Kotlin + Jetpack Compose + `libmpv`)
- **Cross-Platform Watch Party Guest:** Joins PC-hosted Watch Parties via Discord invite links (1-tap **Paste & Join** or `rtxiptv://join` deep links) with 3-tier smooth drift correction, live participant sync pills, portrait split-screen chat, landscape collapsible chat drawer, and fullscreen chat toasts.
- **Mobile GPU Video Enhancements (`vo=gpu-next` / `libplacebo`):**
  - **60FPS Smooth Motion** (`display-resample` + `interpolation` for 60/90/120Hz screens)
  - **GLSL Upscalers:** `CAS Sharpen`, `FSRCNNX 2×`, `ArtCNN 2×`
  - **Auto HDR (SDR → HDR)** inverse tone mapping on HDR OLED displays (auto-bypassed on native HDR10/HLG)
- **Jellyfin & Direct IPTV/M3U Playback** with live Audio & Subtitle track switching.
- **OTA Auto-Updates:** Built-in GitHub Releases APK downloader + native in-place Package Installer.

## Building a Unified Release

```powershell
.\Build-Release.ps1 -Version "1.1.0" -GitHubRepo "mannyd7/rtx-iptv-player"
```
