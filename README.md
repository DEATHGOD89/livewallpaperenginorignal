# LiveWallpaperApp — D3D11 Video Wallpaper Behind Desktop Icons

A .NET 8 application that plays a hardware-decoded video as your Windows desktop wallpaper, rendered **behind desktop icons** using Direct3D 11 and FFmpeg.

---

## How It Works

### The Problem

Getting D3D content to render **behind** desktop icons on modern Windows is notoriously tricky. Several common approaches fail:

| Approach | Result |
|---|---|
| `SetParent` to the bare `WorkerW` | D3D swapchain content becomes invisible |
| `SetWindowPos` to place below the icons `WorkerW` in Z-order | Window stays **above** icons on many systems |
| `DirectComposition` (`CreateTargetForHwnd`) | `E_ACCESSDENIED` (0x80070005) on some configurations |
| `DwmRegisterThumbnail` onto the wallpaper WorkerW | `E_INVALIDARG` — destination windows reject the thumbnail |
| Creating a child window of the bare `WorkerW` | D3D content completely invisible |

### The Solution: Child Window of `Progman`

The **only** approach that worked was making our D3D window a **child of `Progman`** (the Program Manager window) and placing it **below** `SHELLDLL_DefView` (the desktop icons container) within Progman's child-window Z-order.

```
Progman (0x203FA)            ← the desktop shell window
├── OurWindow (0x220556)     ← our D3D swapchain, placed BELOW DefView
├── SHELLDLL_DefView (0x20414) ← desktop icons, rendered ON TOP of us
```

#### Step-by-step

1. **Find `Progman`** via `FindWindow("Progman", null)` — this window already contains the `SHELLDLL_DefView` that holds desktop icons.

2. **Find `SHELLDLL_DefView`** inside Progman via `FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null)`.

3. **Create our window as a `WS_CHILD` of Progman** using `CreateWindowEx` with `WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS` and `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW` extended styles.

4. **Place our window below `SHELLDLL_DefView`** in Z-order within Progman:
   ```csharp
   SetWindowPos(ourHwnd, defView, 0, 0, 0, 0,
       SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
   ```
   This ensures `SHELLDLL_DefView` (icons) renders **above** our D3D content.

5. **Create a D3D11 swapchain** for our child window and render video frames to it.

### Key Insights

- **`Progman` ≠ `WorkerW`**: On your system, `Progman` (class name `"Progman"`) contains the icons via `SHELLDLL_DefView`, while the bare `WorkerW` is a separate wallpaper layer. D3D child windows of `Progman` work correctly; child windows of `WorkerW` do not.

- **Windows version matters**: On Windows 10/11, the desktop architecture can vary. Some systems put `SHELLDLL_DefView` in a `WorkerW` (not `Progman`). Our `WorkerWManager` has fallback strategies for different configurations, but the `Progman` approach was the one that worked here.

- **No `SetParent`**: Creating the window with the correct parent **from the start** avoids the rendering issues that `SetParent` causes with D3D swapchains.

---

## Requirements

- Windows 10 or 11
- [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
- A GPU with Direct3D 11 support
- FFmpeg (distributed via `FFmpeg.AutoGen` NuGet package — binaries included in build output)

## Building & Running

```powershell
cd LiveWallpaperApp
dotnet run --project LiveWallpaper.Host -- "C:\path\to\video.mp4"
```

Press **Ctrl+C** to stop the wallpaper.

## Project Structure

```
LiveWallpaperApp/
├── LiveWallpaper.Host/          ← Entry point (Program.cs — the test harness)
│   └── Program.cs               ← Main logic: Progman child + D3D + video loop
├── LiveWallpaper.Core/
│   ├── Rendering/
│   │   └── DirectXRenderer.cs   ← D3D11 device, swapchain, NV12→RGB shader
│   ├── Utils/
│   │   ├── NativeWindow.cs      ← Win32 window creation (supports child/parent)
│   │   └── WorkerWManager.cs    ← WorkerW/Progman discovery with 3 fallback strategies
│   └── Video/
│       ├── FFmpegDecoder.cs     ← Hardware-accelerated video decoding
│       ├── FrameScheduler.cs    ← Video frame timing
│       └── VideoClock.cs        ← PTS-based clock sync
```

## Troubleshooting

If the wallpaper appears **above** icons:
- Ensure `Progman` is the parent window (not `WorkerW`)
- Verify `SHELLDLL_DefView` exists as a child of `Progman`
- Check that `SetWindowPos(hwnd, defView, ...)` returns `True`

If no video appears:
- Verify the video file path is correct
- Check the console output for FFmpeg decoder errors
- Ensure `D3D11` swapchain creation succeeds

## Credits

Approach inspired by open-source wallpaper tools (Wallpaper Engine, Lively Wallpaper) that use the `Progman` + `0x052C` + child-window technique.
