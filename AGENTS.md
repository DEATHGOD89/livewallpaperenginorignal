# Project State

## Architecture
- **Progman child-window approach**: Wallpaper window is created top-level (WS_POPUP), then reparented under the desktop host (Progman/WorkerW), placed below SHELLDLL_DefView in Z-order
- **Software decoding** via FFmpeg.AutoGen (CPU decode + sws_scale to NV12); the GPU part is rendering only. True D3D11VA hardware decode is a future upgrade.
- **NV12→RGB shader** (Vortice.Direct3D11) converts the uploaded Y/UV planes, BT.709 limited→full range
- **SwapEffect.FlipSequential** + **WS_EX_LAYERED** + **WS_EX_TRANSPARENT** required for correct rendering

## Round 2 (2026-07-26): hardware decoding + power saving
- **D3D11VA hardware decoding with automatic software fallback** (`FFmpegDecoder`): vendor-neutral — Intel QuickSync / NVIDIA NVDEC / AMD VCN all work through it. `get_format` picks `AV_PIX_FMT_D3D11` when offered; GPU frames are transferred to system NV12 via `av_hwframe_transfer_data` and fed through the existing scaler/upload path. If hw init fails, the codec never engages hw, or it breaks mid-stream, the decoder reopens itself in software mode — worst case is the old behavior. The log line "First frame (hardware D3D11VA decode)" / "(software decode)" tells you which path is active.
- **Software fallback is now multi-threaded** (`thread_count = min(cores, 4)`) — the old code decoded even 4K on one core.
- **Scaler created lazily per real frame format** (needed for hw path; NV12→NV12 same-size is a fast copy).
- **Eco Mode** (tray option): every 2nd frame is decoded but not converted/uploaded/presented → half frame rate, roughly half the cost.
- **Pause on Battery** (tray option, default ON) and **pause while session is locked** (SystemEvents.SessionSwitch) — join the existing fullscreen-occlusion pause.
- Options persist in config.json (`EcoMode`, `PauseOnBattery`).

## Audit fixes (2026-07-26)
- **Crash-retry limit actually works now**: `Start(videoFile, resetCrashCount)` — automatic restarts pass `false`, so `MaxCrashRetries` (10) can trigger; previously every auto-restart reset the counter → infinite restart loop.
- **Explorer-restart recovery**: RenderLoop watchdog checks `IsWindow(ourWindow)` every 2s and reattaches when the window died (reliable signal — WorkerW-handle polling was the old false-positive approach). `DoReattach` now retries the host lookup for up to 10s and forces full recreation when the window is dead even if the D3D device is healthy.
- **No-timestamp streams**: `AV_NOPTS_VALUE` frames now fall back to lastPts + 1/fps instead of resetting the clock every frame (was a max-speed decode busy-loop).
- **FrameScheduler**: sleeps in ≤100ms cancellable chunks, total wait capped at 5s (a corrupt PTS could previously freeze the loop and hang Stop()).
- **Occlusion pause**: decoding/rendering pauses while a fullscreen window covers the desktop (checked 1×/s); resumes with clock reset to the last frame.
- **Odd-dimension videos**: NV12 target rounded down to even (odd sizes crashed texture creation every frame).
- **Renderer**: back-buffer RTV cached (valid for D3D11 flip-model); shader-compile failures now throw with the compiler message instead of null-refing.
- **Per-frame allocations** in the decoder hoisted to fields.
- **Log rotation**: log.txt > 5MB rotates to log.old.txt at startup.
- **"Start with Windows"** tray item (HKCU Run key). TaskScheduler NuGet package removed (was never used).
- **Deployment −39MB**: csproj copies only the FFmpeg DLLs actually loaded (avfilter/avdevice dropped; swresample kept — avcodec links it).

## What Was Fixed
- Desktop refresh killing wallpaper → DesktopMonitor watchdog + reattachment
- D3D device lost → full recreate path (device + swapchain + decoder)
- Just parent destroyed → lightweight reparent-only path
- Mismatched DLLs between source and deployment → publish to same folder
- Invisibility below DefView → FlipSequential + WS_EX_LAYERED + WS_EX_TRANSPARENT combo is essential

## Key Insights
- `Progman` ≠ `WorkerW`: on this system, Progman contains `SHELLDLL_DefView` (icons). Bare WorkerW rejects D3D child content.
- Windows version / config varies: some systems put DefView in WorkerW, not Progman.
- `WorkerWManager` has 3 fallback strategies for different desktop layouts.
- Creating the window with the correct parent **from the start** avoids SetParent D3D swapchain issues.
- D3D swapchain with `SwapEffect.FlipSequential` on a `WS_EX_LAYERED` child window renders correctly below DefView.
- `SwapEffect.Discard` worked at top of Z-order but not below DefView.

## Files Changed (this session)

### LiveWallpaper.Core
| File | Status | Purpose |
|------|--------|---------|
| `DesktopMonitor.cs` | **NEW** | Polls every 2s: parent handle, Progman, DefView. Fires callback on hierarchy break |
| `Rendering/DirectXRenderer.cs` | **MODIFIED** | Present returns Result; added CheckDeviceStatus(), RecreateSwapChain() |
| `Utils/NativeWindow.cs` | **MODIFIED** | Added WS_EX_LAYERED + WS_EX_TRANSPARENT to exStyle |

### LiveWallpaper.Host
| File | Status | Purpose |
|------|--------|---------|
| `WallpaperEngine.cs` | **REWRITTEN** | Extracted InitializeDesktopWallpaper(); added DoReattach() with 2 recovery paths; SetLayeredWindowAttributes |
| `Program.cs` | **UNCHANGED** | Tray icon, Start/Stop/Toggle/Change handlers |

### Documentation
| File | Status | Purpose |
|------|--------|---------|
| `README.md` | **NEW** | Explains the problem and the Progman child-window solution |

## What Was Added (this session)
- **Startup delay loop**: `InitializeDesktopWallpaper()` retries Progman lookup 50× × 100ms (5s total) to survive boot race conditions
- **D3D device creation retry**: `DirectXRenderer` constructor retries `D3D11CreateDevice` 10× × 500ms (5s total) for GPU driver init races
- **Improved crash reporting**: `AppDomain.CurrentDomain.UnhandledException` now shows `MessageBox` + log entry
- **Startup log marker**: `=== Live Wallpaper started ===` written to log file on launch

## Known Issues
1. **Old process locks files** — always taskkill before publish
2. **No console output** — WinExe, check `%LOCALAPPDATA%\LiveWallpaper\log.txt`
3. **Self-contained publish ~387 MB** due to FFmpeg native binaries
4. **MSBuild warnings** about obsolete `HandleProcessCorruptedStateExceptions` and nullable fields are pre-existing, not blockers

## Build & Deploy
```powershell
# Kill any running instance first
Get-Process LiveWallpaper.Host -ErrorAction SilentlyContinue | Stop-Process -Force

# Publish everything to deployment folder
dotnet publish .\LiveWallpaper.Host\LiveWallpaper.Host.csproj -c Release -o .\LiveWallpaper\ --self-contained true -r win-x64 -p:PublishSingleFile=true

# Run
.\LiveWallpaper\LiveWallpaper.Host.exe "D:\path\to\video.mp4"
```
