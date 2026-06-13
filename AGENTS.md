# Project State

## Architecture
- **Progman child-window approach**: Wallpaper window is WS_CHILD of Progman, placed below SHELLDLL_DefView in Z-order
- **D3D11 hardware decoding** via FFmpeg.AutoGen + Vortice.Direct3D11
- **NV12→RGB shader** renders Y/UV planes from hardware decoder
- **SwapEffect.FlipSequential** + **WS_EX_LAYERED** + **WS_EX_TRANSPARENT** required for correct rendering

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
