// BackgroundSaver — keep gogh cheap while its window is not the one in front.
//
// Why this exists (evidence from game v4.0.0 / Unity 6000.0.58f2, dump_20261002):
//   * Project.WindowInactiveFpsSwitcher.OnApplicationFocus -> SetFps(FpsType). SetFps's
//     disassembly shows: Fps15 -> vSync=0 & targetFrameRate=15, Fps30 -> 30, Fps60 -> 60,
//     VSync -> vSyncCount=1. So on focus loss the game ONLY drops the frame cap; it never
//     lowers quality. A room at 4K / URP Ultra still costs ~half the GPU at 15 fps.
//   * Project.PeriodicallyResourceReleaseBehaviour.Start uses Observable.Interval(
//     TimeSpan.FromHours(...)) — the game frees unused assets only every few HOURS.
//   * MelonLoader 0.7.3's MelonMod has no OnApplicationFocus/OnApplicationPause callback,
//     so we poll Application.isFocused (GameAssembly: Application.get_isFocused).
//
// While the window is unfocused (after a 1 s debounce) we:
//   * cap the frame rate (cfg HiddenFps, default 3) and clear vSync;
//   * shrink the URP picture: renderScale (default 0.25), MSAA -> 1, shadowDistance -> 0;
//   * push globalTextureMipmapLimit up to TextureMipmapLimit (default 2);
//   * once, after MemoryReleaseDelaySeconds, call Resources.UnloadUnusedAssets() + GC.Collect().
// Everything is restored the moment the window is focused again. Nothing is logged unless
// VerboseLog is on (so alt-tabbing does not spam Latest.log).
//
// Author: XingMang
using System;
using System.Collections;
using System.Runtime.InteropServices;
using MelonLoader;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Profiling;

[assembly: MelonInfo(typeof(BackgroundSaver.BackgroundSaverMod), "BackgroundSaver", "1.0.2", "XingMang")]
[assembly: MelonGame("gogh Japan", "gogh")]

namespace BackgroundSaver
{
    public class BackgroundSaverMod : MelonMod
    {
        // Config
        MelonPreferences_Entry<bool> _enabled;
        MelonPreferences_Entry<int> _hiddenFps;
        MelonPreferences_Entry<float> _hiddenRenderScale;
        MelonPreferences_Entry<bool> _dropMsaaAndShadows;
        MelonPreferences_Entry<int> _textureMipmapLimit;
        MelonPreferences_Entry<bool> _releaseMemory;
        MelonPreferences_Entry<float> _memoryDelaySeconds;
        MelonPreferences_Entry<bool> _verbose;

        // State
        bool _inBackground;
        float _unfocusedSince;
        float _enteredBackgroundAt;

        // Win32 foreground fallback. Application.isFocused can stay false for a moment
        // after alt-tabbing back (or when another window of this process is in front),
        // which used to leave the game stuck at the background cap.
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        IntPtr _mainWindow;
        float _nextMainWindowRefresh;
        // Do not re-snapshot the focused frame rate until the restore has settled.
        float _snapshotBlockedUntil;

        // Frame rate snapshot taken while focused (the game's own switcher may already
        // have overwritten targetFrameRate by the time we notice the focus loss).
        int _focusedTargetFrameRate = 60;
        int _focusedVSync;

        // Picture snapshot (URP asset + texture mipmap limit)
        bool _pictureSaved;
        float _savedRenderScale = 1f;
        int _savedMsaa = 1;
        float _savedShadowDistance;
        bool _mipSaved;
        int _savedMipLimit;

        // Memory release (once per background episode)
        bool _memoryStarted;

        const float DebounceSeconds = 1f;

        public override void OnInitializeMelon()
        {
            MelonPreferences_Category cat = MelonPreferences.CreateCategory("BackgroundSaver");
            _enabled = cat.CreateEntry("Enabled", true,
                description: "Lower the frame rate and quality while the window is not in front, and restore it when focused.");
            _hiddenFps = cat.CreateEntry("HiddenFps", 3,
                description: "Frame cap while unfocused. 0 leaves the game's own cap alone.");
            _hiddenRenderScale = cat.CreateEntry("HiddenRenderScale", 0.25f,
                description: "URP render scale while unfocused (0.1..1). 1 renders at full size.");
            _dropMsaaAndShadows = cat.CreateEntry("DropMsaaAndShadows", true,
                description: "Also set MSAA to 1 and shadow distance to 0 while unfocused.");
            _textureMipmapLimit = cat.CreateEntry("TextureMipmapLimit", 2,
                description: "globalTextureMipmapLimit while unfocused (0 = do not touch).");
            _releaseMemory = cat.CreateEntry("ReleaseMemory", true,
                description: "After the delay below, free unused assets once (Resources.UnloadUnusedAssets + GC).");
            _memoryDelaySeconds = cat.CreateEntry("MemoryReleaseDelaySeconds", 5f,
                description: "How long the window must stay unfocused before unused assets are freed.");
            _verbose = cat.CreateEntry("VerboseLog", false,
                description: "Log each engage/restore and the memory freed. Off by default to keep Latest.log clean.");

            MelonLogger.Msg("[BackgroundSaver] loaded");
        }

        public override void OnUpdate()
        {
            bool focused;
            try { focused = Application.isFocused; }
            catch { return; }
            if (!focused && IsGameWindowForeground()) focused = true;

            float now = Time.realtimeSinceStartup;

            if (focused)
            {
                _unfocusedSince = 0f;

                // Restore FIRST, then snapshot. Snapshotting before the restore used to read the
                // background frame cap (e.g. 10) back into _focusedTargetFrameRate, so returning
                // from an alt-tab could leave the game capped at the hidden rate.
                if (_inBackground) LeaveBackground();
                else { RestorePicture(); RestoreMipLimit(); }   // retry a restore that failed mid-transition

                // Remember the game's own focused settings for a correct restore, but only
                // after the restore settled and never while the value still looks like the
                // inactive (15) or hidden (3) cap.
                if (Time.realtimeSinceStartup >= _snapshotBlockedUntil)
                {
                    try
                    {
                        int fps = Application.targetFrameRate;
                        int vsync = QualitySettings.vSyncCount;
                        if (vsync > 0 || fps <= 0 || fps >= 30)
                        {
                            _focusedTargetFrameRate = fps;
                            _focusedVSync = vsync;
                        }
                    }
                    catch { }
                }

                return;
            }

            if (_inBackground)
            {
                if (!_enabled.Value) { LeaveBackground(); return; }
                if (_releaseMemory.Value && !_memoryStarted
                    && now - _enteredBackgroundAt >= _memoryDelaySeconds.Value)
                {
                    _memoryStarted = true;
                    try { MelonCoroutines.Start(ReleaseMemory()); }
                    catch (Exception e) { Log("memory release could not start: " + e.Message); }
                }
                return;
            }

            if (!_enabled.Value) return;

            if (_unfocusedSince <= 0f) _unfocusedSince = now;
            if (now - _unfocusedSince < DebounceSeconds) return;

            EnterBackground(now);
        }

        public override void OnApplicationQuit()
        {
            if (_inBackground) LeaveBackground();
        }

        void EnterBackground(float now)
        {
            _inBackground = true;
            _enteredBackgroundAt = now;
            _memoryStarted = false;

            ApplyPicture();
            if (_hiddenFps.Value > 0) ApplyFrameRate(_hiddenFps.Value);
            ApplyMipLimit();

            Log("unfocused -> fps=" + _hiddenFps.Value
                + " renderScale=" + _hiddenRenderScale.Value.ToString("0.##")
                + (_dropMsaaAndShadows.Value ? " msaa=1 shadows=0" : "")
                + (_textureMipmapLimit.Value > 0 ? " mipLimit=" + _textureMipmapLimit.Value : ""));
        }

        void LeaveBackground()
        {
            _inBackground = false;
            RestoreMipLimit();
            RestorePicture();
            RestoreFrameRate();
            _snapshotBlockedUntil = Time.realtimeSinceStartup + 0.75f;
            Log("focused -> restored");
        }

        void ApplyFrameRate(int fps)
        {
            try { QualitySettings.vSyncCount = 0; } catch { }
            try { Application.targetFrameRate = fps; } catch { }
        }

        void RestoreFrameRate()
        {
            int vsync = _focusedVSync;
            int fps = _focusedTargetFrameRate;
            // 3/15 is the background or the game's inactive cap, never a real focused mode.
            // If that was captured, fall back to the game's own vsync mode.
            if (vsync <= 0 && (fps <= 0 || fps < 30)) { vsync = 1; fps = 60; }
            try { QualitySettings.vSyncCount = vsync; } catch { }
            try { Application.targetFrameRate = fps; } catch { }
        }

        /// <summary>True when the actual Win32 foreground window is the game's own window.
        /// Covers the moment Application.isFocused still reports false after alt-tabbing back.</summary>
        bool IsGameWindowForeground()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                IntPtr main = MainWindow();
                if (main != IntPtr.Zero) return fg == main;
                uint pid;
                GetWindowThreadProcessId(fg, out pid);
                return pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            }
            catch { return false; }
        }

        IntPtr MainWindow()
        {
            float now = Time.realtimeSinceStartup;
            if (_mainWindow == IntPtr.Zero || now >= _nextMainWindowRefresh)
            {
                _nextMainWindowRefresh = now + 2f;
                try { _mainWindow = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle; }
                catch { _mainWindow = IntPtr.Zero; }
            }
            return _mainWindow;
        }

        void ApplyMipLimit()
        {
            int limit = _textureMipmapLimit.Value;
            if (limit <= 0 || _mipSaved) return;
            try
            {
                _savedMipLimit = QualitySettings.globalTextureMipmapLimit;
                _mipSaved = true;
                QualitySettings.globalTextureMipmapLimit = Mathf.Max(0, limit);
            }
            catch { _mipSaved = false; }
        }

        void RestoreMipLimit()
        {
            if (!_mipSaved) return;
            // Keep _mipSaved until the write actually succeeds, so a failed restore is retried
            // on the next focused frame instead of being lost (which would strand the blurry
            // reduced-mip texture state).
            try { QualitySettings.globalTextureMipmapLimit = _savedMipLimit; _mipSaved = false; } catch { }
        }

        void ApplyPicture()
        {
            UniversalRenderPipelineAsset urp = Urp();
            if (urp == null) return;
            try
            {
                if (!_pictureSaved)
                {
                    _savedRenderScale = urp.renderScale;
                    _savedMsaa = urp.msaaSampleCount;
                    _savedShadowDistance = urp.shadowDistance;
                    _pictureSaved = true;
                }
                urp.renderScale = Mathf.Clamp(_hiddenRenderScale.Value, 0.1f, 1f);
                if (_dropMsaaAndShadows.Value)
                {
                    urp.msaaSampleCount = 1;
                    urp.shadowDistance = 0f;
                }
            }
            catch { }
        }

        void RestorePicture()
        {
            if (!_pictureSaved) return;
            UniversalRenderPipelineAsset urp = Urp();
            // Do NOT clear _pictureSaved yet: if the pipeline asset is temporarily unavailable
            // (scene transition) or a setter throws, we must keep the saved values and retry on
            // the next focused frame. Clearing it first used to lose the original renderScale and
            // leave the game permanently at 0.25 (blurry).
            if (urp == null) return;
            bool ok = true;
            try { urp.renderScale = _savedRenderScale; } catch { ok = false; }
            try { urp.msaaSampleCount = _savedMsaa; } catch { ok = false; }
            try { urp.shadowDistance = _savedShadowDistance; } catch { ok = false; }
            if (ok) _pictureSaved = false;
        }

        static UniversalRenderPipelineAsset Urp()
        {
            try
            {
                RenderPipelineAsset rp = GraphicsSettings.currentRenderPipeline;
                if (rp == null) return null;
                return rp.TryCast<UniversalRenderPipelineAsset>();
            }
            catch { return null; }
        }

        IEnumerator ReleaseMemory()
        {
            string before = Mem();
            AsyncOperation op = null;
            try { op = Resources.UnloadUnusedAssets(); } catch { }
            if (op != null) yield return op;
            try { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); } catch { }
            Log("freed unused assets: " + before + " -> " + Mem());
        }

        static string Mem()
        {
            long alloc = -1, reserved = -1, ws = -1;
            try { alloc = Profiler.GetTotalAllocatedMemoryLong() / (1024 * 1024); } catch { }
            try { reserved = Profiler.GetTotalReservedMemoryLong() / (1024 * 1024); } catch { }
            try { ws = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024); } catch { }
            return "unityAlloc=" + alloc + "MB unityReserved=" + reserved + "MB ws=" + ws + "MB";
        }

        void Log(string msg)
        {
            try { if (_verbose != null && _verbose.Value) MelonLogger.Msg("[BackgroundSaver] " + msg); }
            catch { }
        }
    }
}
