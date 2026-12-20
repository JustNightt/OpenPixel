using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    // ========================================================================
    // IslandTabsRenderer (C# .NET 10)
    // - Commits queued slider/theme changes atomically at the start of the frame
    // - Supports Disableable Game Overlay (Off/Hide completely, SlimStrip, Normal)
    // - Includes built-in Calendar in the Island view (0.5.92)
    // - Includes Free Buff coding agent integration & zero-placeholder empty states
    // ========================================================================
    public static partial class IslandTabsRenderer
    {
        private static long _lastCapturesScanMs;
        private static List<string> _recentCaptures = new();
        private static int _calendarMonthOffset = 0; // 0 = real current month (DateTime.Today)
        private static int _shelfPageOffset = 0;
        private static ClipboardEntry? _clipCopiedEntry;
        private static long _clipCopiedUntilMs;

        private static bool CopyClipboardEntryNow(ClipboardEntry chosen)
        {
            if (chosen == null) return false;
            WindowsSystemHooks.SuppressNextClipboardUpdate(1600);
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    if (chosen.Category == ClipboardCategory.Images && !string.IsNullOrEmpty(chosen.ImagePath) && File.Exists(chosen.ImagePath))
                    {
                        byte[] bytes = File.ReadAllBytes(chosen.ImagePath);
                        using var ms = new MemoryStream(bytes);
                        using var raw = Image.FromStream(ms);
                        using var bmp = new Bitmap(raw);
                        Clipboard.SetImage(bmp);
                        return true;
                    }
                    if (chosen.Category == ClipboardCategory.Files && chosen.FilePaths.Count > 0)
                    {
                        var sc = new System.Collections.Specialized.StringCollection();
                        foreach (string fp in chosen.FilePaths)
                        {
                            if (File.Exists(fp) || Directory.Exists(fp)) sc.Add(fp);
                        }
                        if (sc.Count > 0)
                        {
                            Clipboard.SetFileDropList(sc);
                            return true;
                        }
                    }
                    if (!string.IsNullOrEmpty(chosen.Text))
                    {
                        Clipboard.SetText(chosen.Text, TextDataFormat.UnicodeText);
                        return true;
                    }
                    return false;
                }
                catch
                {
                    if (attempt < 3) System.Threading.Thread.Sleep(25);
                }
            }
            return false;
        }

        private static List<string> GetRecentCapturesCached()
        {
            long now = Environment.TickCount64;
            if (now - _lastCapturesScanMs < 3000) return _recentCaptures;
            _lastCapturesScanMs = now;
            var list = new List<string>();
            try
            {
                string dir = ConfigManager.GetCapturesDirectory();
                if (Directory.Exists(dir))
                {
                    var files = new DirectoryInfo(dir).GetFiles("*.png");
                    Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                    for (int i = 0; i < Math.Min(4, files.Length); ++i) list.Add(files[i].FullName);
                }
            }
            catch { }
            _recentCaptures = list;
            return list;
        }

        public static RectangleF[] GetIslandWidgetSlotRects(float bodyLeft, float bodyTop, float bodyW, float height)
        {
            float gap = 10.0f;
            float tileW = (bodyW - gap) * 0.5f;
            float availH = Math.Max(148.0f, height - 48.0f);
            float topH = (availH - gap) * 0.5f;
            float botY = bodyTop + topH + gap;
            float botH = availH - topH - gap;
            return new[]
            {
                new RectangleF(bodyLeft, bodyTop, tileW, topH),
                new RectangleF(bodyLeft + tileW + gap, bodyTop, tileW, topH),
                new RectangleF(bodyLeft, botY, tileW, botH),
                new RectangleF(bodyLeft + tileW + gap, botY, tileW, botH)
            };
        }

        public static RectangleF GetShelfTileRect(float bodyLeft, float bodyTop, float bodyW, int index)
        {
            float slotW = Math.Min(92.0f, (bodyW - 12.0f) / 5.0f);
            float x = bodyLeft + index * slotW;
            return new RectangleF(x, bodyTop + 34.0f, slotW - 4.0f, 96.0f);
        }

        public static string FormatTimeSec(double sec)
        {
            int total = Math.Max(0, (int)sec);
            return $"{total / 60}:{(total % 60):D2}";
        }

        public static void ComputeCurrentIslandGeometry(
            GlobalAppState state, float canvasW,
            out float outLeft, out float outTop, out float outW, out float outH, out float outRadius)
        {
            var s = state.Settings;

            // Disableable Game Overlay Mode Handling (only hide for actual fullscreen games when configured)
            if (state.IsFullscreenGameActive && !state.IslandOpen && !state.ToastActive)
            {
                if (!s.GameOverlayMasterEnabled || s.GameOverlayMode == GameOverlayMode.OffHideCompletely)
                {
                    outLeft = (canvasW - 10.0f) * 0.5f;
                    outTop = -100.0f;
                    outW = 0.0f;
                    outH = 0.0f;
                    outRadius = 0.0f;
                    return;
                }
                if (s.GameOverlayMode == GameOverlayMode.SlimStrip)
                {
                    outW = 386.0f * (s.PillSizePercent / 100.0f);
                    outH = 22.0f * (s.PillSizePercent / 100.0f);
                    outTop = 0.0f;
                    outLeft = (canvasW - outW) * 0.5f;
                    outRadius = 11.0f * s.CornerRadiusScale;
                    return;
                }
            }

            // The demo drives width/height with the open/close spring (preserving its
            // subtle overshoot on open) and lets OPEN — our FadeSpring, stepped with
            // the fade spec — carry radius and cross-fade.
            float openT = Math.Clamp(state.OpenSpring.Value / 100.0f, 0.0f, 1.15f);
            float notchT = Math.Clamp(state.NotchSpring.Value / 100.0f, 0.0f, 1.0f);
            float recT = Math.Clamp(state.RecSpring.Value / 100.0f, 0.0f, 1.0f);
            float slimT = Math.Clamp(state.SlimIdleSpring.Value / 100.0f, 0.0f, 1.0f);

            // Lock the normal closed notch permanently to the user's configured PillSizePercent
            // so charging, mic, notifications, lyrics, and other animations never shrink or enlarge it.
            // Only the slim idle strip over apps (slimT) and the expanded open card (openT) change size.
            float pillScale = Math.Clamp(s.PillSizePercent / 100.0f, 0.70f, 2.00f);
            float normalPillW = DipMetrics.PillW * pillScale;
            float normalPillH = DipMetrics.PillH * pillScale;

            // ONLY the slim idling strip over apps (slimT == 1) uses customizable idle length & width (0% = completely hidden).
            float idleLenFactor = Math.Clamp(s.IdleNotchLengthPercent / 100.0f, 0.0f, 1.5f);
            float idleWidthFactor = Math.Clamp(s.IdleNotchWidthPercent / 100.0f, 0.0f, 2.5f);
            bool hideIdleCompletely = (idleLenFactor <= 0.01f || idleWidthFactor <= 0.01f) && slimT > 0.90f &&
                                      !state.IslandOpen && !state.ToastActive &&
                                      !state.IsRecordingScreen && !state.ObsRecordingActive;
            if (hideIdleCompletely)
            {
                outLeft = (canvasW - 10.0f) * 0.5f;
                outTop = -24.0f;
                outW = 0.0f;
                outH = 0.0f;
                outRadius = 0.0f;
                return;
            }
            // Customizable idle length (154px at 100%) and idle width/thickness (0% = Hidden, 1..250% = 2.0..14.0 DIP, always smoothly visible!)
            float idleBaseW = idleLenFactor <= 0.01f ? 48.0f : (154.0f * idleLenFactor);
            float idleBaseH = idleWidthFactor <= 0.01f
                ? 1.0f
                : Math.Clamp(2.0f + idleWidthFactor * 2.5f + (idleWidthFactor > 1.0f ? (idleWidthFactor - 1.0f) * 4.5f : 0.0f), 2.0f, 14.0f);
            float targetPillW = normalPillW + (idleBaseW - normalPillW) * slimT;
            float targetPillH = normalPillH + (idleBaseH - normalPillH) * slimT;

            // Morph pill width & height smoothly on a shared spring.
            // Temporarily expand the pill horizontally when an active toast/notification message
            // is longer than the user's configured normalPillW, then spring smoothly back once done!
            if (state.ToastActive && !state.IslandOpen)
            {
                string fullMsg = string.IsNullOrEmpty(state.ToastSubtitle)
                    ? (state.ToastTitle ?? "")
                    : $"{state.ToastTitle} \u00B7 {state.ToastSubtitle}";
                float extraLeftRight = state.ToastPopupType == TopPopupType.VerificationCode
                    ? 142.0f
                    : (state.ToastPreviewImage != null ? 72.0f : 52.0f);
                float estTextW = fullMsg.Length * 7.2f * Math.Clamp(s.TextScale, 0.85f, 1.4f);
                float neededToastW = estTextW + extraLeftRight;
                if (neededToastW > targetPillW)
                {
                    targetPillW = Math.Clamp(neededToastW, normalPillW, Math.Min(canvasW - 24.0f, 540.0f));
                }
            }
            if (state.SnapNextGeometryFrame)
            {
                state.SnapNextGeometryFrame = false;
                state.PillWidthSpring.Snap(targetPillW);
                state.PillHeightSpring.Snap(targetPillH);
            }
            else
            {
                state.PillWidthSpring.SetTarget(targetPillW, s.ReduceMotion);
                state.PillHeightSpring.SetTarget(targetPillH, s.ReduceMotion);
            }
            float pillW = Math.Max(48.0f, state.PillWidthSpring.Value);
            float pillH = Math.Max(2.0f, state.PillHeightSpring.Value);

            // If ActivePanel was mutated directly outside SelectPanel (e.g. drag-drop,
            // snapshots, or tests) while PanelSpring is settled at 100, sync ShownPanel.
            if (state.ActivePanel != state.ShownPanel && state.PanelSpring.Target > 50.0f && state.PanelSpring.IsSettled())
            {
                state.ShownPanel = state.ActivePanel;
            }

            // The hero demo keeps one 400 DIP card for every tab, and resizes height
            // smoothly via SPRING.close once the outgoing panel fades out and ShownPanel swaps.
            PanelId shownPanel = state.ShownPanel;
            float targetCardW = shownPanel switch
            {
                PanelId.Terminal => DipMetrics.CardWTerminal,
                PanelId.GitHub => DipMetrics.CardWGitHub,
                PanelId.Music when state.ShowLyricsInIsland => 560.0f,
                _ => 492.0f
            };
            float targetCardH = ThemeSpec.GetExpandedHeight(shownPanel);
            if (shownPanel == PanelId.Music && state.ShowLyricsInIsland)
            {
                targetCardH += 140.0f;
            }
            else if (shownPanel == PanelId.Notifications && state.Notifications.Count > 0)
            {
                int visNotifs = Math.Clamp(state.Notifications.Count, 1, 6);
                targetCardH = Math.Max(targetCardH, 36.0f + visNotifs * 68.0f + 42.0f);
            }
            // The shelf never grows into a second row: it shows five tiles with a pager
            // chevron, so its card stays 156 DIP however many files it holds.
            state.SnapPanelNextFrame = false;
            state.CardWidthSpring.SetTarget(targetCardW, s.ReduceMotion);
            state.CardHeightSpring.SetTarget(targetCardH, s.ReduceMotion);

            float textFit = s.TextScale < 0.99f
                ? Math.Clamp(0.84f + (s.TextScale - 0.70f) * 0.53f, 0.84f, 1.0f)
                : Math.Clamp(1.0f + (s.TextScale - 1.0f) * 0.45f, 1.0f, 1.30f);
            float openSizeScale = Math.Max(
                s.OpenSizePercent / 100.0f,
                1.0f + Math.Max(0.0f, s.PillSizePercent / 100.0f - 1.0f) * 0.55f);
            float cardW = Math.Max(DipMetrics.PillW, state.CardWidthSpring.Value) * openSizeScale * textFit;
            float cardH = Math.Max(DipMetrics.PillH, state.CardHeightSpring.Value) * openSizeScale * textFit;

            outW = pillW + (cardW - pillW) * openT;
            outH = pillH + (cardH - pillH) * openT;

            float islandGap = DipMetrics.TopOffsetIsland + s.TopEdgeDistanceDip;
            float rawTop = (notchT <= 0.5f) ? (islandGap * (1.0f - notchT * 2.0f)) : 0.0f;
            // Connect flush to the roof (0px) when in the slim idle / maximized / fullscreen strip state
            outTop = rawTop * (1.0f - slimT);

            if (s.Edge == EdgePlacement.LeftEdge) outLeft = outTop;
            else if (s.Edge == EdgePlacement.RightEdge) outLeft = canvasW - outW - outTop;
            else outLeft = (canvasW - outW) * 0.5f;

            float kRadius = Math.Clamp(state.FadeSpring.Value / 100.0f, 0.0f, 1.0f);
            float baseRadius = 18.0f + (36.0f - 18.0f) * kRadius;
            float maxR = slimT > 0.25f ? outH * 0.92f : outH * 0.5f;
            outRadius = Math.Min(maxR, Math.Max(5.0f, baseRadius * Math.Clamp(s.CornerRadiusScale, 0.15f, 1.0f)));
        }

        // What the glass was last built for. A change asks for a new picture at
        // once, so an old tab or app can never stay behind the glass.
        private static string _glassKey = "";
        // Milliseconds from "tab changed" to "new page drawn", and the last capture cost.
        public static long LastTabSwitchMs = -1;
        public static long WorstTabSwitchMs = -1;

        /// <summary>
        /// Draws the given pages once into a throwaway surface, so the one-time font,
        /// icon and path setup is paid at startup instead of on the first tab switch.
        /// Nothing is shown on screen.
        /// </summary>
        public static void WarmPageCache(GlobalAppState state, params PanelId[] pages)
        {
            if (state == null || pages == null || pages.Length == 0) return;
            lock (state.SyncRoot)
            {
                bool prevOpen = state.IslandOpen;
                PanelId prevShown = state.ShownPanel, prevActive = state.ActivePanel;
                float prevPanel = state.PanelSpring.Value;
                bool prevFreeze = SkiaLiquidGlass.FreezeBackdropCapture;
                try
                {
                    SkiaLiquidGlass.FreezeBackdropCapture = true;
                    state.IslandOpen = true;
                    state.PanelSpring.Snap(100.0f);
                    using var probe = new LiquidGlassRenderer();
                    foreach (PanelId page in pages)
                    {
                        state.ShownPanel = page;
                        state.ActivePanel = page;
                        if (!probe.BeginLayeredFrame(560, 420, 1.0f)) continue;
                        RenderIslandFrame(probe, state, new Rectangle(0, 0, 560, 420), 560, 420, 0.5f, () => { }, _ => { });
                        probe.EndLayeredFrame(IntPtr.Zero, new Point(0, 0), 255);
                    }
                }
                catch { }
                finally
                {
                    SkiaLiquidGlass.FreezeBackdropCapture = prevFreeze;
                    state.ShownPanel = prevShown;
                    state.ActivePanel = prevActive;
                    state.IslandOpen = prevOpen;
                    state.PanelSpring.Snap(prevPanel);
                }
            }
        }

        public static void RenderIslandFrame(
            LiquidGlassRenderer r, GlobalAppState state,
            Rectangle windowScreenRect, float canvasW, float canvasH, float timeSec,
            Action onOpenSettings, Action<WidgetType> onToggleDesktopWidget)
        {
            // Commit any queued slider/theme updates atomically on the render tick!
            state.CommitPendingParametersOnRenderTick();

            lock (state.SyncRoot)
            {
                r.Opacity = 1.0f;
                r.TextScaleMultiplier = 1.0f;
                r.ClearHitRegions();

                bool glassDirty = state.GlassDirty;
                state.GlassDirty = false;
                // Only invalidate Liquid Glass when what's BEHIND the notch changes (not when switching tabs inside the notch!)
                string glassKey = $"{state.IslandOpen}|{state.IsFullscreenGameActive}|"
                    + $"{state.ActiveFullscreenApp}|{state.IsForegroundMaximized}";
                if (glassDirty || glassKey != _glassKey)
                {
                    _glassKey = glassKey;
                    SkiaLiquidGlass.InvalidateBackdrop();
                }

                ComputeCurrentIslandGeometry(state, canvasW, out float left, out float top, out float width, out float height, out float radius);
                if (width <= 1.0f || height <= 1.0f) return;

                var s = state.Settings;
                float openScaleT = Math.Clamp(state.OpenSpring.Value / 100.0f, 0.0f, 1.0f);
                float openSizeScale = Math.Max(
                    s.OpenSizePercent / 100.0f,
                    1.0f + Math.Max(0.0f, s.PillSizePercent / 100.0f - 1.0f) * 0.55f);
                float openTextScale = 1.0f + (openSizeScale - 1.0f) * openScaleT;
                // When open, scale text with openSizeScale (not double-multiplying PillSizePercent * OpenSizePercent)
                // so larger sizes never overflow the bottom of Shelf or other tabs.
                float pillFactor = 1.0f + (s.PillSizePercent / 100.0f - 1.0f) * (1.0f - openScaleT);
                r.TextScaleMultiplier = Math.Clamp(pillFactor * openTextScale * 1.06f, 0.72f, 1.65f);
                // Cross-faded surface: a theme switch eases in instead of hard-cutting.
                ThemeSpec theme = state.CurrentTheme;
                float notchFactor01 = Math.Clamp(state.NotchSpring.Value / 100.0f, 0.0f, 1.0f);
                float openFactor01 = Math.Clamp(state.FadeSpring.Value / 100.0f, 0.0f, 1.0f);
                // A collapsed island is one clean capsule: the notch ears flare out above it
                // and the ambience dots land on the telemetry text, which reads as a second
                // layer stacked on the idle line and on the fullscreen game strip.
                bool collapsedShape = height < 12.0f ||
                    (state.IsFullscreenGameActive && !state.IslandOpen && s.GameOverlayMasterEnabled &&
                     s.GameOverlayMode == GameOverlayMode.SlimStrip);

                // Keep the slim idling / fullscreen strip connected flush to the roof with smooth rounded bottom corners
                float shapeNotch = collapsedShape ? 1.0f : notchFactor01;
                // When collapsed to the slim 5.5px top strip over apps/browsers, paint an invisible 1/255 alpha
                // hover zone (16px tall) so Windows UpdateLayeredWindow alpha hit-testing always catches the cursor.
                if (collapsedShape && !state.IslandOpen)
                {
                    float catchW = Math.Max(width + 32.0f, 112.0f);
                    float catchL = left + (width - catchW) * 0.5f;
                    r.FillRoundedRect(new RectangleF(catchL, 0.0f, catchW, Math.Max(height + 10.0f, 16.0f)),
                        6.0f, Color.FromArgb(1, 0, 0, 0));
                }
                using GraphicsPath path = r.CreateIslandOrNotchPath(left, top, width, height, radius, shapeNotch, s.Edge);
                Region prevClip = r.G.Clip;
                r.G.SetClip(path, CombineMode.Replace);

                // 1. Surface Fill: Exact Kyant0/AndroidLiquidGlass C# port covering the full
                // flared notch silhouette — including the idling strip so it blurs its real background fast & efficiently.
                bool drewGlass = false;
                if (s.Theme == SurfaceTheme.LiquidGlass || s.Theme == SurfaceTheme.CandyGlass || s.Theme == SurfaceTheme.Acrylic)
                {
                    float flare = (s.Edge == EdgePlacement.TopCenter && shapeNotch > 0.5f)
                        ? DipMetrics.FlareR * ((shapeNotch - 0.5f) * 2.0f)
                        : 0.0f;
                    float glassL = left - flare;
                    float glassW = width + flare * 2.0f;
                    int sampleH = collapsedShape
                        ? Math.Max(20, (int)MathF.Ceiling(height * r.DpiScale))
                        : Math.Max(4, (int)MathF.Ceiling(height * r.DpiScale));
                    var subScreen = new Rectangle(
                        windowScreenRect.Left + (int)(glassL * r.DpiScale),
                        windowScreenRect.Top + (int)(top * r.DpiScale),
                        Math.Max(16, (int)(glassW * r.DpiScale)),
                        sampleH);
                    bool liveGlass = state.IslandOpen || state.PointerInsideIsland;
                    bool springsMoving = !state.OpenSpring.IsSettled() || !state.PanelSpring.IsSettled() ||
                                         !state.CardWidthSpring.IsSettled() || !state.CardHeightSpring.IsSettled() ||
                                         !state.ToastSpring.IsSettled() || !state.SlimIdleSpring.IsSettled();
                    // Keep blur & sheen parameters invariant across collapse-to-idle and audio animations so
                    // SkiaLiquidGlass slices smoothly from its persistent blurred zone without mid-animation recapture flashes!
                    // Speed beats CPU: follow the real screen every frame while the glass
                    // moves or the pointer is on it. An open, still island keeps its picture.
                    float glassRefreshMs = (springsMoving || liveGlass) ? 33.0f : 120.0f;
                    SkiaLiquidGlass.GlassClarity = s.GlassClarity;
                    drewGlass = r.RenderLiquidGlassBackdrop(
                        subScreen, glassL, top, glassW, collapsedShape ? Math.Max(height, 6.0f) : height,
                        s.GlassBlurRadius,
                        s.Theme, radius * r.DpiScale, collapsedShape ? 0.0f : flare * r.DpiScale,
                        reuseWithoutCaptureMs: 0.0f,
                        minRefreshIntervalMs: glassRefreshMs,
                        cornerSheen: 1.0f);
                    if (drewGlass && !collapsedShape)
                    {
                        int minScrim = state.IslandOpen ? 42 : 22;
                        int maxScrim = state.IslandOpen ? 186 : 158;
                        r.ApplyAdaptiveGlassLegibilityScrim(
                            new RectangleF(left - 20, top - 20, width + 40, height + 40),
                            1.0f, s.Theme, minScrim, maxScrim);
                    }
                    else if (drewGlass && collapsedShape)
                    {
                        // Subtle translucent tint on the blurred idle glass strip (no heavy black scrim, no flat white)
                        Color idleTint = s.Theme switch
                        {
                            SurfaceTheme.CandyGlass => Color.FromArgb(62, 218, 92, 170),
                            SurfaceTheme.Acrylic    => Color.FromArgb(56, 28, 32, 42),
                            _                       => Color.FromArgb(8, 255, 255, 255)
                        };
                        r.FillRoundedRect(new RectangleF(left - 20, top - 20, width + 40, height + 40), 1.0f, idleTint);
                    }
                }

                if (!drewGlass)
                {
                    Color surfaceFill = s.Theme switch
                    {
                        // See-through fallback: never a bright white wash over a game.
                        SurfaceTheme.LiquidGlass => Color.FromArgb(
                            Math.Clamp(46 + (int)(s.GlassBlurRadius * 2.0f), 40, 130), 18, 20, 26),
                        SurfaceTheme.CandyGlass  => Color.FromArgb(185, 212, 88, 168),
                        SurfaceTheme.Acrylic     => Color.FromArgb(175, 42, 46, 58),
                        _                        => theme.Fill
                    };
                    if (state.IsFullscreenGameActive && !state.IslandOpen && !s.GameStripShowBackground)
                    {
                        surfaceFill = Color.FromArgb(4, 0, 0, 0);
                    }
                    r.FillRoundedRect(new RectangleF(left - 20, top - 20, width + 40, height + 40), 1.0f, surfaceFill);
                }

                // 2. Full-Bleed Album-Art Backdrop:
                //    - Resting notch: soft blurred wash of the song's colors (never plain black!)
                //    - Expanded Music card: 6-strip distorted/ribbed album-art backdrop swaying gently like the reference design
                if (s.CardBackground == CardBackgroundMode.AlbumColours && state.Media.HasSession && !collapsedShape &&
                    s.Theme != SurfaceTheme.PureWhite && s.Theme != SurfaceTheme.PureBlack)
                {
                    bool isExpandedMusic = state.IslandOpen && state.ShownPanel == PanelId.Music;
                    if (isExpandedMusic)
                    {
                        float kAmb = Math.Clamp(state.FadeSpring.Value / 100.0f, 0.0f, 1.0f);
                        float ambA = Math.Clamp(0.85f + 0.15f * kAmb, 0.0f, 1.0f)
                                   * Math.Clamp(state.PanelSpring.Value / 100.0f, 0.0f, 1.0f)
                                   * Math.Max(0.85f, state.AlbumBgEase);
                        r.RenderAlbumBackdrop(state.Media, left, top, width, height, ambA, timeSec, expandedRibbed: true);
                    }
                    else if (!state.IslandOpen)
                    {
                        r.RenderAlbumBackdrop(state.Media, left, top, width, height, 0.92f, timeSec, expandedRibbed: false);
                    }
                }

                // 3. Soft Theme Ambience Particles (each side fades with the cross-fade)
                float themeBlend = state.ThemeBlendProgress01;
                if (!collapsedShape)
                {
                    if (themeBlend < 0.995f)
                        r.RenderThemeAmbience(state.ThemeBlendFrom, left, top, width, height, timeSec, 1.0f - themeBlend);
                    if (themeBlend > 0.005f)
                        r.RenderThemeAmbience(state.ThemeBlendTo, left, top, width, height, timeSec, themeBlend);
                }

                // 4. Resting Face when closed
                float restingAlpha = Math.Clamp(1.0f - openFactor01 / 0.3f, 0.0f, 1.0f);
                if (restingAlpha > 0.02f)
                {
                    r.Opacity = restingAlpha;
                    RenderRestingFace(r, state, left, top, width, height, theme, timeSec);
                    r.Opacity = 1.0f;
                }

                // 5. Expanded Card Content when open
                // Keep the top tab strip steady across tab switches (never blink out with PanelSpring).
                float openAlpha = Math.Clamp((openFactor01 - 0.3f) / 0.5f, 0.0f, 1.0f);
                float panelAlpha = Math.Clamp(state.PanelSpring.Value / 100.0f, 0.0f, 1.0f);
                if (openAlpha > 0.02f)
                {
                    r.Opacity = openAlpha;
                    RenderTopTabBar(r, state, left, top, width, theme, onOpenSettings);

                    float bodyAlpha = openAlpha * panelAlpha;
                    if (bodyAlpha > 0.02f)
                    {
                        r.Opacity = bodyAlpha;
                        RenderActiveTabBody(r, state, left, top, width, height, theme, timeSec, onToggleDesktopWidget);
                    }
                    r.Opacity = 1.0f;
                }

                // Crisp 1.25px specular gradient rim shine along the notch edges across all themes
                if (s.HigherContrast)
                {
                    using var rimPen = new Pen(Color.FromArgb(155, 255, 255, 255), 2.2f);
                    r.G.DrawPath(rimPen, path);
                }
                else
                {
                    // Crisp thin white optical glass border integrated along the notch silhouette
                    // (matching the reference rim: brighter thin highlight along sides & curves, soft bottom)
                    Color rimTop = theme.IsLight
                        ? Color.FromArgb(62, 12, 12, 14)
                        : (drewGlass ? Color.FromArgb(108, 255, 255, 255)
                            : (s.Theme == SurfaceTheme.Black || s.Theme == SurfaceTheme.PureBlack
                                ? Color.FromArgb(84, 255, 255, 255)
                                : Color.FromArgb(102, 255, 255, 255)));
                    Color rimBot = theme.IsLight
                        ? Color.FromArgb(28, 12, 12, 14)
                        : Color.FromArgb(drewGlass ? 78 : 58, 255, 255, 255);
                    using var rimGrad = new LinearGradientBrush(
                        new RectangleF(left - 20.0f, top, width + 40.0f, Math.Max(4.0f, height)),
                        rimTop, rimBot, 90.0f);
                    using var rimPen = new Pen(rimGrad, 1.05f);
                    r.G.DrawPath(rimPen, path);
                }

                // 3-second hover tooltip for any button in the open notch
                if (state.IslandOpen && state.FadeSpring.Value > 85.0f)
                {
                    RenderHoverTooltip(r, state, left, top, width, height);
                }

                r.G.Clip = prevClip;

                // One line per tab change: the time from "tab changed" to "new page drawn".
                if (state.TabSwitchRequestedMs > 0)
                {
                    long took = ConfigManager.GetTickMs() - state.TabSwitchRequestedMs;
                    state.TabSwitchRequestedMs = 0;
                    LastTabSwitchMs = took;
                    if (WorstTabSwitchMs < took) WorstTabSwitchMs = took;
                    Console.WriteLine($"GLASS_TAB_SWITCH ms={took} captureMs={SkiaLiquidGlass.LastCaptureMs:F1}");
                }
            }
        }

        public static string GetWidgetIconName(string wid) => (wid ?? "").ToLowerInvariant() switch
        {
            "batteries" => "battery",
            "stats" => "gauge",
            "weather" => "cloud-sun",
            "calendar" => "calendar",
            "focus" => "timer",
            "clock" or "worldclock" or "analogclock" or "flipclock" or "dayclock" => "clock",
            "netspeed" => "activity",
            "nowplaying" or "vinylplayer" or "albumcard" => "music",
            "lyricscard" => "message-circle",
            "minimalclock" => "clock",
            "todo" => "check-square",
            "photos" => "image",
            "friends" => "users",
            "quote" => "quote",
            "countdown" => "hourglass",
            "stocks" => "trending-up",
            _ => "layout-grid"
        };

        public static string GetWidgetDisplayName(string wid) => (wid ?? "").ToLowerInvariant() switch
        {
            "batteries" => "Batteries",
            "stats" => "System stats",
            "weather" => "Weather",
            "calendar" => "Today",
            "focus" => "Focus timer",
            "clock" or "worldclock" => "World clock",
            "analogclock" => "Analog clock",
            "flipclock" => "Flip clock",
            "dayclock" => "Custom date",
            "netspeed" => "Net speed",
            "nowplaying" => "Now Playing",
            "vinylplayer" => "Vinyl player",
            "albumcard" => "Album cover",
            "lyricscard" => "Live lyrics",
            "minimalclock" => "Minimal clock",
            "todo" => "To-Do",
            "photos" => "Photos",
            "friends" => "Online friends",
            "quote" => "Daily quote",
            "countdown" => "Countdown",
            _ => wid ?? "Widget"
        };

        private static string GetButtonTooltip(string hitId, GlobalAppState state)
        {
            if (string.IsNullOrEmpty(hitId)) return "";
            if (hitId.StartsWith("pinw-", StringComparison.Ordinal))
            {
                string wid = hitId.Substring(5);
                return $"{GetWidgetDisplayName(wid)} · Right-click to unpin";
            }
            if (hitId.StartsWith("tab-", StringComparison.Ordinal) && int.TryParse(hitId.Substring(4), out int tid))
            {
                return (PanelId)tid switch
                {
                    PanelId.Music => "Music — Now playing, controls & lyrics",
                    PanelId.Web => "Web — Quick pinned browser apps",
                    PanelId.Notifications => "Notifications & live alerts",
                    PanelId.Chat => "Stream chat — Twitch & YouTube live chat",
                    PanelId.Shelf => "File shelf — Drag & drop files to hold or share",
                    PanelId.Clipboard => "Clipboard history & pinned clips",
                    PanelId.Widgets => "Widgets — Right-click any widget to pin to top",
                    PanelId.Controls => "Controls — Volume, brightness, mixer & Easy Snap",
                    PanelId.Launcher => "Quick launcher — 6 customizable app slots",
                    PanelId.Calls => "Microphone & calls — Mute toggle & live monitor",
                    PanelId.PhoneDeck => "Phone Deck — Connect your Android companion",
                    PanelId.Terminal => "Terminal — Quick command runner",
                    PanelId.GitHub => "GitHub — Repo notifications & pull requests",
                    PanelId.AiChat => "AI Chat — Ask questions without leaving your app",
                    PanelId.AiUsage => "AI Usage — Track token & model usage",
                    PanelId.Discord => "Discord — Voice status & quick mute/deafen",
                    PanelId.Memory => "RAM Optimizer — Free up memory & trim heavy apps",
                    _ => ""
                };
            }
            return hitId switch
            {
                "m-pal" => "Album gradient — Match notch background to song colors",
                "m-loop" => "Loop — Repeat the current track",
                "music-lyrics" => "Live lyrics — Show synced lyrics inside the notch",
                "music-lyrics-fs" => "Fullscreen lyrics — Open BetterLyrics overlay",
                "m-play" or "music-play" => "Play / Pause current media",
                "m-prev" or "music-prev" => "Previous track",
                "m-next" or "music-next" => "Next track",
                "music-scrub" => "Seek — Drag to scrub through the song",
                "top-settings" or "gear" => "OpenPixel Settings",
                "top-mic-dot" => "Microphone active — Click to mute/unmute mic",
                "w-mode-tabs" => "Tabs view — Give each widget a full-size page",
                "w-mode-grid" => "Grid view — Show 4 widgets in a 2×2 grid",
                "w-bell" => "Reminders — View & create timed reminders",
                "pinw-unpin" => "Unpin this widget from the top bar",
                "ctrl-vol" => "Master volume — Drag to adjust",
                "ctrl-bright" => "Screen brightness — Drag to adjust",
                "ctrl-mixer" => "App volume mixer — Control each app individually",
                "ctrl-easysnap" => "Easy Snap — Window snapping zone layouts",
                "mem-clean" => "Smart Clean — Free background app RAM safely without stalling active apps",
                "mem-deep" => "Deep Clean (Admin) — Purge Windows Standby List, Modified Pages & File Cache",
                "mem-auto" => "Keep RAM Low — Continuously trims background RAM every 25s (active app safe)",
                _ when hitId.StartsWith("mem-trim-", StringComparison.Ordinal) => "Trim this app's unused RAM right now",
                _ when hitId.StartsWith("wtab-", StringComparison.Ordinal) => "Switch widget · Right-click to pin to notch top",
                _ => ""
            };
        }

        private static void RenderHoverTooltip(LiquidGlassRenderer r, GlobalAppState state, float cardLeft, float cardTop, float cardW, float cardH)
        {
            long now = Environment.TickCount64;
            if (!r.TryGetHoverRegion(state.PointerDipX, state.PointerDipY, out string hitId, out RectangleF hitRect) ||
                string.IsNullOrEmpty(hitId))
            {
                state.HoveredHitId = "";
                state.HoveredHitSinceMs = 0;
                state.HoveredHitRect = RectangleF.Empty;
                return;
            }

            if (!string.Equals(state.HoveredHitId, hitId, StringComparison.Ordinal))
            {
                state.HoveredHitId = hitId;
                state.HoveredHitSinceMs = now;
                state.HoveredHitRect = hitRect;
                return;
            }

            if (now - state.HoveredHitSinceMs < 3000) return;

            string tip = GetButtonTooltip(hitId, state);
            if (string.IsNullOrEmpty(tip)) return;

            float tipW = Math.Clamp(tip.Length * 5.8f + 22.0f, 96.0f, Math.Max(120.0f, cardW - 20.0f));
            float tipH = 22.0f;
            float tipX = Math.Clamp(hitRect.X + (hitRect.Width - tipW) * 0.5f, cardLeft + 10.0f, cardLeft + cardW - tipW - 10.0f);
            float tipY = hitRect.Bottom + 6.0f;
            if (tipY + tipH > cardTop + cardH - 6.0f)
                tipY = Math.Max(cardTop + 6.0f, hitRect.Top - tipH - 6.0f);

            var tipRect = new RectangleF(tipX, tipY, tipW, tipH);
            r.FillRoundedRect(tipRect, 9.0f, Color.FromArgb(242, 18, 19, 24));
            r.DrawRoundedRect(tipRect, 9.0f, Color.FromArgb(88, 255, 255, 255), 1.0f);
            r.DrawTextStr(tip, tipRect, 8.8f, true, Color.FromArgb(250, 245, 245, 248), hAlign: StringAlignment.Center);
        }

        private static float EaseHover(GlobalAppState state, string key, bool hovered)
        {
            float target = hovered ? 1.0f : 0.0f;
            state.HoverTargets[key] = target;
            if (!state.HoverAlphas.TryGetValue(key, out float val))
            {
                state.HoverAlphas[key] = target;
                return target;
            }
            return val;
        }

        private static Color LerpCol(Color a, Color b, float t)
        {
            t = Math.Clamp(t, 0.0f, 1.0f);
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        private static float BackOut(float u)
        {
            float x = u - 1.0f;
            return 1.0f + 2.1f * x * x * x + 1.1f * x * x;
        }

        private static void ComputeCoverSwoosh(GlobalAppState state, float timeSec, out float offsetX, out float scale, out float fade)
        {
            if (state.Settings.ReduceMotion) { offsetX = 0.0f; scale = 1.0f; fade = 1.0f; return; }
            float t = timeSec - state.SwapAtSec;
            int dir = state.SwapDir >= 0 ? 1 : -1;
            // Single-step smooth slide + crossfade (no double-flip or vanish-reappear)
            if (t >= 0.0f && t < 0.24f)
            {
                float u = t / 0.24f;
                float inv = 1.0f - u;
                float easeOut = 1.0f - inv * inv * inv;
                offsetX = dir * 12.0f * (1.0f - easeOut);
                scale = 0.94f + 0.06f * easeOut;
                fade = 0.25f + 0.75f * easeOut;
                return;
            }
            offsetX = 0.0f;
            scale = 1.0f;
            fade = 1.0f;
        }

        private static void ComputeSwapShift(GlobalAppState state, float timeSec, out float shiftY, out float fade)
        {
            if (state.Settings.ReduceMotion) { shiftY = 0.0f; fade = 1.0f; return; }
            float t = timeSec - state.SwapAtSec;
            if (t >= 0.0f && t < 0.14f)
            {
                float u = t / 0.14f;
                float easeIn = u * u;
                shiftY = -6.0f * easeIn;
                fade = 1.0f - easeIn;
                return;
            }
            if (t >= 0.14f && t < 0.42f)
            {
                float u = (t - 0.14f) / 0.28f;
                float inv = 1.0f - u;
                float easeOut = 1.0f - inv * inv * inv;
                shiftY = 8.0f * (1.0f - easeOut);
                fade = easeOut;
                return;
            }
            shiftY = 0.0f;
            fade = 1.0f;
        }

        private static float KickNudge(float kickSec, float timeSec, bool reduced)
        {
            if (reduced) return 0.0f;
            float t = timeSec - kickSec;
            if (t < 0.0f || t > 0.45f) return 0.0f;
            return t < 0.06f ? (t / 0.06f) : MathF.Exp(-(t - 0.06f) / 0.09f) * MathF.Cos((t - 0.06f) * 18.0f);
        }

        private static bool IsLocalMediaFile(MediaSessionState media)
        {
            if (media == null || !media.HasSession) return false;
            string t = (media.Title ?? "").Trim().ToLowerInvariant();
            if (t.EndsWith(".mp3") || t.EndsWith(".mp4") || t.EndsWith(".mkv") || t.EndsWith(".wav") ||
                t.EndsWith(".flac") || t.EndsWith(".m4a") || t.EndsWith(".aac") || t.EndsWith(".ogg") ||
                t.EndsWith(".avi") || t.EndsWith(".mov") || t.EndsWith(".webm") || t.EndsWith(".wmv"))
                return true;
            string app = (media.SourceAppId ?? "").ToLowerInvariant();
            if ((app.Contains("vlc") || app.Contains("zunevideo") || app.Contains("wmplayer") || app.Contains("mpv")) &&
                string.IsNullOrWhiteSpace(media.Artist))
                return true;
            return false;
        }

        private static Color AlbumArtistTint(Color dom, Color fallback)
        {
            float r = dom.R / 255.0f, g = dom.G / 255.0f, b = dom.B / 255.0f;
            float mx = MathF.Max(r, MathF.Max(g, b)), mn = MathF.Min(r, MathF.Min(g, b));
            float d = mx - mn;
            if (d < 0.04f) return fallback;
            float l = (mx + mn) * 0.5f;
            float s = l > 0.5f ? d / (2.0f - mx - mn) : d / (mx + mn);
            if (s < 0.12f) return fallback;
            float h = mx == r ? (g - b) / d + (g < b ? 6.0f : 0.0f)
                    : mx == g ? (b - r) / d + 2.0f
                    : (r - g) / d + 4.0f;
            h *= 60.0f;
            // Match island.js tintOf(): text at lightness 0.72, saturation boosted 1.1x
            float ns = Math.Clamp(s * 1.1f, 0.0f, 1.0f);
            float nl = 0.72f;
            float c = (1.0f - MathF.Abs(2.0f * nl - 1.0f)) * ns;
            float hp = ((h % 360.0f) + 360.0f) % 360.0f / 60.0f;
            float x = c * (1.0f - MathF.Abs(hp % 2.0f - 1.0f));
            float rr, gg, bb;
            if (hp < 1) { rr = c; gg = x; bb = 0; }
            else if (hp < 2) { rr = x; gg = c; bb = 0; }
            else if (hp < 3) { rr = 0; gg = c; bb = x; }
            else if (hp < 4) { rr = 0; gg = x; bb = c; }
            else if (hp < 5) { rr = x; gg = 0; bb = c; }
            else { rr = c; gg = 0; bb = x; }
            float m = nl - c * 0.5f;
            return Color.FromArgb(255,
                Math.Clamp((int)MathF.Round((rr + m) * 255.0f), 0, 255),
                Math.Clamp((int)MathF.Round((gg + m) * 255.0f), 0, 255),
                Math.Clamp((int)MathF.Round((bb + m) * 255.0f), 0, 255));
        }

        // Renders the active media square with smooth color-shifting gradient and
        // soft radial album glow while playing, settling cleanly when paused or idle.
        private static void RenderAnimatedMediaSquare(
            LiquidGlassRenderer r, GlobalAppState state, RectangleF rect, float radius,
            float playT, float timeSec, bool isResting)
        {
            var media = state.Media;
            Color dom = media.HasSession ? media.DominantColor : Color.FromArgb(255, 78, 179, 255);
            Color sec = media.HasSession ? media.SecondaryColor : Color.FromArgb(255, 26, 122, 240);
            float phase = (0.5f + 0.5f * MathF.Sin(timeSec * 2.4f)) * playT;
            float angle = (timeSec * 48.0f * playT + 35.0f) % 360.0f;
            Color c1 = LerpCol(dom, sec, phase);
            Color c2 = LerpCol(sec, Color.FromArgb(255, Math.Min(255, dom.R + 46), Math.Min(255, dom.G + 36), Math.Min(255, dom.B + 56)), 0.35f + 0.5f * phase);

            // Soft radial glow behind the expanded cover (matches island.js blur(22px) halo)
            if (!isResting && media.HasSession)
            {
                float glow = 0.55f * playT * state.AlbumBgEase * r.Opacity;
                if (glow > 0.01f)
                {
                    var halo = new RectangleF(rect.X - 28.0f, rect.Y - 28.0f, rect.Width + 56.0f, rect.Height + 56.0f);
                    using var gp = new GraphicsPath();
                    gp.AddEllipse(halo);
                    using var pgb = new PathGradientBrush(gp)
                    {
                        CenterColor = Color.FromArgb((int)Math.Clamp(glow * 145.0f, 0, 255), c1.R, c1.G, c1.B),
                        SurroundColors = new[] { Color.FromArgb(0, c1.R, c1.G, c1.B) }
                    };
                    r.G.FillPath(pgb, gp);
                }
            }

            if (media.HasSession && media.AlbumArt != null)
            {
                try
                {
                    using var covClip = r.CreateIslandOrNotchPath(rect.X, rect.Y, rect.Width, rect.Height, radius, 0.0f, EdgePlacement.TopCenter);
                    Region prevArtClip = r.G.Clip;
                    r.G.SetClip(covClip, CombineMode.Intersect);
                    r.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    r.G.DrawImage(media.AlbumArt, rect);
                    r.G.Clip = prevArtClip;
                    return;
                }
                catch { }
            }

            if (media.HasSession)
            {
                using var path = r.CreateIslandOrNotchPath(rect.X, rect.Y, rect.Width, rect.Height, radius, 0.0f, EdgePlacement.TopCenter);
                using var grad = new LinearGradientBrush(rect, c1, c2, angle);
                r.G.FillPath(grad, path);
                r.DrawLucideIcon("music", rect.X + rect.Width * 0.5f, rect.Y + rect.Height * 0.5f,
                    isResting ? 12.0f : 24.0f, ThemeSpec.AdaptiveInkForBackground(c1));
            }
            else
            {
                r.FillRoundedRect(rect, radius, Color.FromArgb(36, 255, 255, 255));
                using (var tp = RoundedRectPath(rect, radius))
                using (var sheen = new LinearGradientBrush(
                    new RectangleF(rect.X, rect.Y, rect.Width, Math.Max(4.0f, rect.Height * 0.55f)),
                    Color.FromArgb(42, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90.0f))
                {
                    Region prevC = r.G.Clip;
                    r.G.SetClip(tp, CombineMode.Intersect);
                    r.G.FillRectangle(sheen, rect.X, rect.Y, rect.Width, rect.Height * 0.55f);
                    r.G.Clip = prevC;
                }
                r.DrawRoundedRect(rect, radius, Color.FromArgb(68, 255, 255, 255), 1.0f);
                r.DrawLucideIcon("music", rect.X + rect.Width * 0.5f, rect.Y + rect.Height * 0.5f,
                    isResting ? 12.0f : 24.0f, Color.FromArgb(205, 255, 255, 255));
            }
        }

        private static void RenderRestingFace(
            LiquidGlassRenderer r, GlobalAppState state,
            float left, float top, float width, float height, ThemeSpec theme, float timeSec)
        {
            // When collapsed into the slim top idling line, keep it a pure clean themed strip.
            if (height < 12.0f) return;

            var s = state.Settings;
            float cy = top + height * 0.5f;

            // 1. Fullscreen 10 Hz Game Strip (when Mode == SlimStrip)
            if (state.IsFullscreenGameActive && !state.IslandOpen && !state.ToastActive &&
                s.GameOverlayMasterEnabled && s.GameOverlayMode == GameOverlayMode.SlimStrip)
            {
                string line = "";
                if (s.GameStripShowFps)
                    line += state.Telemetry.FpsAvailable ? $"FPS {(int)state.Telemetry.Fps}   " : "FPS --   ";
                if (s.GameStripShowCpu)
                {
                    line += $"CPU {(int)state.Telemetry.CpuPercent}%";
                    if (s.GameStripShowTemps && state.Telemetry.CpuTempAvailable) line += $" {(int)state.Telemetry.CpuTempC}\u00B0";
                    line += "   ";
                }
                if (s.GameStripShowGpu) line += $"GPU {(int)state.Telemetry.GpuPercent}%   ";
                if (s.GameStripShowRam) line += $"RAM {(int)state.Telemetry.RamPercent}%   ";
                if (s.GameStripShowNet)
                {
                    line += s.GameStripNetInMbps
                        ? $"\u2193 {(state.Telemetry.NetDownKbps / 1000.0f):F1} Mbps   "
                        : $"\u2193 {(int)state.Telemetry.NetDownKbps} Kbps   ";
                }
                line += DateTime.Now.ToString("HH:mm");
                r.DrawTextStr(line, new RectangleF(left + 6, top, width - 12, height), 10.5f, true, theme.TextPrimary, mono: true, hAlign: StringAlignment.Center);
                return;
            }

            // 2. Top-Center Pop-Ups (Volume, Brightness, Mic Mute, Color Picker, Free Buff Alert, Reminder)
            if (state.ToastActive)
            {
                if (ConfigManager.GetTickMs() > state.ToastExpireMs && !state.ToastIsReminder)
                {
                    state.ToastActive = false;
                    state.ToastPopupType = TopPopupType.None;
                }
                else
                {
                    if (state.ToastPopupType == TopPopupType.Volume || state.ToastPopupType == TopPopupType.Brightness)
                    {
                        r.DrawLucideIcon(state.ToastPopupType == TopPopupType.Volume ? "volume" : "sun", left + 20, cy, 14, theme.TextPrimary);
                        float trackL = left + 36, trackR = left + width - 48, trackW = Math.Max(20, trackR - trackL);
                        r.FillRoundedRect(new RectangleF(trackL, cy - 3, trackW, 6), 3, Color.FromArgb(46, 255, 255, 255));
                        float fillW = trackW * Math.Clamp(state.ToastProgress01, 0.0f, 1.0f);
                        if (fillW > 2) r.FillRoundedRect(new RectangleF(trackL, cy - 3, fillW, 6), 3, theme.TextPrimary);
                        r.DrawTextStr(state.ToastTitle, new RectangleF(trackR + 4, top, 40, height), 11.0f, true, theme.TextPrimary, mono: true, hAlign: StringAlignment.Far);
                        return;
                    }
                    if (state.ToastPopupType == TopPopupType.Charging)
                    {
                        // WinOrbit-smooth spring fade + Volume-Up style emerald green bar with lightning bolt
                        float toastAlpha = Math.Clamp(state.ToastSpring.Value / 100.0f, 0.0f, 1.0f);
                        float prevOp = r.Opacity;
                        r.Opacity = prevOp * toastAlpha;
                        float elapsed = Math.Max(0.0f, (ConfigManager.GetTickMs() - state.ToastStartMs) / 1000.0f);
                        // Smooth ease-out-back icon pop (0.65 -> 1.0 with tiny bounce)
                        float tPop = Math.Clamp(elapsed / 0.34f, 0.0f, 1.0f);
                        float back = 1.0f + 2.2f * MathF.Pow(tPop - 1.0f, 3.0f) + 1.2f * MathF.Pow(tPop - 1.0f, 2.0f);
                        float iconScale = 0.65f + 0.35f * Math.Clamp(back, 0.0f, 1.12f);

                        Color green = Color.FromArgb(255, 48, 209, 88);
                        Color brightGreen = Color.FromArgb(255, 134, 255, 168);
                        r.DrawLucideIcon("zap", left + 20.0f, cy, 14.5f * iconScale, brightGreen, 1.6f);

                        float trackL = left + 36.0f, trackR = left + width - 48.0f, trackW = Math.Max(24.0f, trackR - trackL);
                        r.FillRoundedRect(new RectangleF(trackL, cy - 3.0f, trackW, 6.0f), 3.0f, Color.FromArgb(42, 48, 209, 88));
                        float barEase = 1.0f - MathF.Pow(1.0f - Math.Clamp(elapsed / 0.42f, 0.0f, 1.0f), 3.0f);
                        float fillW = trackW * Math.Clamp(state.ToastProgress01, 0.06f, 1.0f) * (0.20f + 0.80f * barEase);
                        if (fillW > 2.0f)
                        {
                            r.FillRoundedRect(new RectangleF(trackL, cy - 3.0f, fillW, 6.0f), 3.0f, green);
                            float sheenX = trackL + ((elapsed * 1.15f) % 1.0f) * Math.Max(4.0f, fillW - 14.0f);
                            r.FillRoundedRect(new RectangleF(sheenX, cy - 3.0f, Math.Min(16.0f, fillW), 6.0f), 3.0f, Color.FromArgb(135, 224, 255, 234));
                        }
                        r.DrawTextStr(state.ToastTitle, new RectangleF(trackR + 4.0f, top, 40.0f, height), 11.0f, true, brightGreen, mono: true, hAlign: StringAlignment.Far);
                        r.Opacity = prevOp;
                        return;
                    }
                    if (state.ToastPopupType == TopPopupType.Usb ||
                        state.ToastPopupType == TopPopupType.Wifi ||
                        state.ToastPopupType == TopPopupType.Bluetooth ||
                        state.ToastPopupType == TopPopupType.AgentNudge)
                    {
                        // WinOrbit-style smooth concentric tile card:
                        // 1. Tile arrives first with an ease-out-back spring bounce (0.6 -> 1.0)
                        // 2. Title & subtitle glide in a beat behind (+55ms / +105ms)
                        float toastAlpha = Math.Clamp(state.ToastSpring.Value / 100.0f, 0.0f, 1.0f);
                        float prevOp = r.Opacity;
                        float elapsed = Math.Max(0.0f, (ConfigManager.GetTickMs() - state.ToastStartMs) / 1000.0f);

                        float tTile = Math.Clamp(elapsed / 0.36f, 0.0f, 1.0f);
                        float tileEase = 1.0f + 2.1f * MathF.Pow(tTile - 1.0f, 3.0f) + 1.1f * MathF.Pow(tTile - 1.0f, 2.0f);
                        float tileScale = 0.62f + 0.38f * Math.Clamp(tileEase, 0.0f, 1.10f);

                        float tTitle = Math.Clamp((elapsed - 0.055f) / 0.28f, 0.0f, 1.0f);
                        float titleEase = 1.0f - MathF.Pow(1.0f - tTitle, 3.0f);
                        float tSub = Math.Clamp((elapsed - 0.105f) / 0.28f, 0.0f, 1.0f);
                        float subEase = 1.0f - MathF.Pow(1.0f - tSub, 3.0f);

                        Color acc = state.ToastPopupType == TopPopupType.Bluetooth
                            ? Color.FromArgb(255, 10, 132, 255)
                            : state.ToastAccent;

                        // Concentric rounded icon tile scaled cleanly to the configured pill height
                        bool isAgentToast = state.ToastPopupType == TopPopupType.AgentNudge;
                        bool isNotchAiToast = isAgentToast && IsNotchAiName(state.ToastAppName);
                        float baseTile = Math.Clamp(height - 10.0f, 20.0f, 36.0f);
                        float tileSz = baseTile * tileScale;
                        float tileCx = left + 10.0f + baseTile * 0.5f;
                        var tileRect = new RectangleF(tileCx - tileSz * 0.5f, cy - tileSz * 0.5f, tileSz, tileSz);
                        float tileR = Math.Max(6.0f, tileSz * 0.30f);

                        r.Opacity = prevOp * toastAlpha * Math.Clamp(tTile * 1.8f, 0.0f, 1.0f);
                        if (!isAgentToast)
                        {
                            using (var tilePath = RoundedRectPath(tileRect, tileR))
                            {
                                using var grad = new LinearGradientBrush(
                                    tileRect,
                                    Color.FromArgb(Math.Clamp((int)(88 * r.Opacity), 0, 255), acc.R, acc.G, acc.B),
                                    Color.FromArgb(Math.Clamp((int)(36 * r.Opacity), 0, 255), acc.R, acc.G, acc.B),
                                    90.0f);
                                r.G.FillPath(grad, tilePath);
                                using var rimPen = new Pen(Color.FromArgb(Math.Clamp((int)(120 * r.Opacity), 0, 255), acc.R, acc.G, acc.B), 1.0f);
                                r.G.DrawPath(rimPen, tilePath);
                            }
                        }

                        if (state.ToastPopupType == TopPopupType.Usb)
                        {
                            r.DrawLucideIcon("usb", tileCx, cy, 16.5f * tileScale, acc, 1.75f);
                        }
                        else if (state.ToastPopupType == TopPopupType.Bluetooth)
                        {
                            r.DrawLucideIcon("bluetooth", tileCx, cy, 16.5f * tileScale, Color.FromArgb(255, 132, 196, 255), 1.8f);
                        }
                        else if (state.ToastPopupType == TopPopupType.AgentNudge)
                        {
                            if (isNotchAiToast)
                            {
                                // Simulated Notch AI alert keeps the green background with the crisp N logo
                                TryDrawAgentBadge(r, state.ToastAppName, tileRect);
                            }
                            else
                            {
                                // Real app/agent notifications: no colored background box — bigger app logo + tiny status outline
                                Bitmap realIcon = AppIcons.ForAppName(state.ToastAppName);
                                if (realIcon != null)
                                {
                                    float iconPad = Math.Max(2.0f, tileSz * 0.06f);
                                    var imgRect = new RectangleF(tileRect.X + iconPad, tileRect.Y + iconPad,
                                        Math.Max(4.0f, tileRect.Width - iconPad * 2.0f), Math.Max(4.0f, tileRect.Height - iconPad * 2.0f));
                                    r.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                    r.G.DrawImage(realIcon, imgRect);
                                }
                                else if (!TryDrawAgentBadge(r, state.ToastAppName, RectangleF.Inflate(tileRect, -1.5f, -1.5f)))
                                {
                                    r.DrawLucideIcon("sparkles", tileCx, cy, 18.0f * tileScale, acc, 1.8f);
                                }
                                // Tiny status outline: green = finished, yellow = awaiting input, red = stopped
                                using (var outlinePath = RoundedRectPath(tileRect, tileR))
                                using (var outlinePen = new Pen(Color.FromArgb(Math.Clamp((int)(215 * r.Opacity), 0, 255), acc.R, acc.G, acc.B), 1.5f))
                                {
                                    r.G.DrawPath(outlinePen, outlinePath);
                                }
                            }
                        }
                        else // Wifi: smooth sequential expanding arcs inside the concentric tile
                        {
                            float wcy = cy + 5.5f * tileScale;
                            r.FillCircle(tileCx, wcy, 1.9f * tileScale, acc);
                            for (int a = 1; a <= 3; a++)
                            {
                                float arcT = Math.Clamp((elapsed - a * 0.08f) / 0.22f, 0.0f, 1.0f);
                                float rad = a * 4.2f * tileScale;
                                int alpha = Math.Clamp((int)((40 + 205 * arcT) * r.Opacity), 0, 255);
                                using var wp = new Pen(Color.FromArgb(alpha, acc.R, acc.G, acc.B), 1.65f)
                                {
                                    StartCap = LineCap.Round,
                                    EndCap = LineCap.Round
                                };
                                r.G.DrawArc(wp, tileCx - rad, wcy - rad, rad * 2.0f, rad * 2.0f, 225.0f, 90.0f);
                            }
                        }

                        // Staggered Title & Subtitle glide-in centered cleanly inside the configured pill height
                        float textX = left + 16.0f + baseTile;
                        float textW = Math.Max(40.0f, width - (textX - left) - 14.0f);
                        float titleDx = (1.0f - titleEase) * 8.0f;
                        float subDx = (1.0f - subEase) * 8.0f;
                        float titleH = Math.Min(18.0f, height * 0.46f);
                        float subH = Math.Min(15.0f, height * 0.40f);
                        float blockTop = top + Math.Max(2.0f, (height - (titleH + subH)) * 0.5f);

                        r.Opacity = prevOp * toastAlpha * titleEase;
                        r.DrawTextStr(state.ToastTitle, new RectangleF(textX + titleDx, blockTop, textW, titleH),
                            height < 36.0f ? 10.2f : 11.2f, true, theme.TextPrimary);

                        string subText = state.ToastPopupType == TopPopupType.Bluetooth
                            ? "Bluetooth \u00B7 Connected"
                            : state.ToastSubtitle;
                        r.Opacity = prevOp * toastAlpha * subEase;
                        r.DrawTextStr(subText, new RectangleF(textX + subDx, blockTop + titleH - 1.0f, textW, subH),
                            height < 36.0f ? 8.6f : 9.2f, false, theme.TextMuted);

                        r.Opacity = prevOp;
                        return;
                    }
                    if (state.ToastPopupType == TopPopupType.VerificationCode)
                    {
                        float toastAlpha = Math.Clamp(state.ToastSpring.Value / 100.0f, 0.0f, 1.0f);
                        float prevOp = r.Opacity;
                        float elapsed = Math.Max(0.0f, (ConfigManager.GetTickMs() - state.ToastStartMs) / 1000.0f);

                        // Ease-out-back pop animation for badge tile + staggered glide-in for sender & code
                        float tTile = Math.Clamp(elapsed / 0.36f, 0.0f, 1.0f);
                        float tileEase = 1.0f + 2.1f * MathF.Pow(tTile - 1.0f, 3.0f) + 1.1f * MathF.Pow(tTile - 1.0f, 2.0f);
                        float tileScale = 0.62f + 0.38f * Math.Clamp(tileEase, 0.0f, 1.10f);
                        float tText = Math.Clamp((elapsed - 0.06f) / 0.28f, 0.0f, 1.0f);
                        float textEase = 1.0f - MathF.Pow(1.0f - tText, 3.0f);

                        Color acc = state.ToastOtpCopied
                            ? Color.FromArgb(255, 48, 209, 88)
                            : theme.Accent;

                        // Left badge tile with animated lock/check icon
                        float baseTile = Math.Clamp(height - 10.0f, 22.0f, 34.0f);
                        float tileSz = baseTile * tileScale;
                        float tileCx = left + 10.0f + baseTile * 0.5f;
                        var tileRect = new RectangleF(tileCx - tileSz * 0.5f, cy - tileSz * 0.5f, tileSz, tileSz);
                        r.Opacity = prevOp * toastAlpha * Math.Clamp(tTile * 1.8f, 0.0f, 1.0f);
                        r.FillRoundedRect(tileRect, Math.Max(6.0f, tileSz * 0.30f), Color.FromArgb(52, acc.R, acc.G, acc.B));
                        r.DrawRoundedRect(tileRect, Math.Max(6.0f, tileSz * 0.30f), Color.FromArgb(145, acc.R, acc.G, acc.B), 1.1f);
                        r.DrawLucideIcon(state.ToastOtpCopied ? "check" : "lock",
                            tileCx, cy, Math.Clamp(tileSz * 0.46f, 11.0f, 16.5f), acc, 1.85f);

                        // Right "Copy" / "Copied" pill button
                        r.Opacity = prevOp * toastAlpha * textEase;
                        string btnLabel = state.ToastOtpCopied ? "Copied" : "Copy";
                        float copyW = MeasureButtonWidth(r, state, "Copied", 10.2f, true, 18.0f, 54.0f, 78.0f);
                        float copyH = Math.Clamp(height - 12.0f, 22.0f, 28.0f);
                        var copyBtn = new RectangleF(left + width - copyW - 10.0f, cy - copyH * 0.5f, copyW, copyH);
                        float cHov = EaseHover(state, "otp-copy", r.IsHovered(copyBtn, state.PointerDipX, state.PointerDipY));
                        Color btnFill = state.ToastOtpCopied
                            ? Color.FromArgb(240, 48, 209, 88)
                            : Color.FromArgb((int)(225 + 30 * cHov), theme.Accent.R, theme.Accent.G, theme.Accent.B);
                        r.FillRoundedRect(copyBtn, copyH * 0.5f, btnFill);
                        r.DrawTextStr(btnLabel, copyBtn, 10.2f, true,
                            ThemeSpec.AdaptiveInkForBackground(btnFill), hAlign: StringAlignment.Center);

                        string rawCode = state.ToastOtpCode ?? "";
                        r.AddHitRegion("otp-copy", copyBtn, () =>
                        {
                            if (!string.IsNullOrEmpty(rawCode))
                            {
                                try
                                {
                                    var th = new System.Threading.Thread(() =>
                                    {
                                        try { System.Windows.Forms.Clipboard.SetText(rawCode); } catch { }
                                    });
                                    th.SetApartmentState(System.Threading.ApartmentState.STA);
                                    th.Start();
                                    th.Join(400);
                                }
                                catch { }
                            }
                            lock (state.SyncRoot)
                            {
                                state.ToastOtpCopied = true;
                                state.ToastExpireMs = ConfigManager.GetTickMs() + 1400;
                            }
                            WindowsSystemHooks.RequestUiWake();
                        });

                        // Middle: sender/source on top + bold spaced verification code centered cleanly inside pill height
                        float textX = left + 16.0f + baseTile + (1.0f - textEase) * 8.0f;
                        float textW = Math.Max(52.0f, copyBtn.X - textX - 8.0f);
                        string senderLine = string.IsNullOrWhiteSpace(state.ToastTitle) ? "Verification Code" : state.ToastTitle;
                        string displayCode = rawCode.Length == 6 && long.TryParse(rawCode, out _)
                            ? rawCode.Substring(0, 3) + " " + rawCode.Substring(3, 3)
                            : rawCode;
                        float senderH = Math.Min(14.0f, height * 0.36f);
                        float codeH = Math.Min(20.0f, height * 0.54f);
                        float blockTop = top + Math.Max(2.0f, (height - (senderH + codeH)) * 0.5f);
                        r.DrawTextStr(senderLine, new RectangleF(textX, blockTop, textW, senderH),
                            height < 36.0f ? 8.2f : 9.0f, false, theme.TextMuted);
                        r.DrawTextStr(displayCode, new RectangleF(textX, blockTop + senderH - 1.0f, textW, codeH),
                            height < 36.0f ? 12.0f : 14.2f, true, theme.TextPrimary, mono: true);

                        r.Opacity = prevOp;
                        return;
                    }
                    if (state.ToastPopupType == TopPopupType.MicMute)
                    {
                        Color col = state.GlobalMicMuted ? Color.FromArgb(255, 255, 69, 58) : Color.FromArgb(255, 48, 209, 88);
                        r.DrawLucideIcon("mic", left + 18, cy, 14, col);
                        string timerStr = state.Sensors.MicCallStartMs > 0
                            ? FormatTimeSec((ConfigManager.GetTickMs() - state.Sensors.MicCallStartMs) / 1000.0)
                            : "0:00";
                        r.DrawTextStr(timerStr, new RectangleF(left + 32, top, 80, height), 11.5f, true, theme.TextPrimary, mono: true);
                        r.DrawTextStr(state.ToastTitle, new RectangleF(left + 110, top, width - 124, height), 12.0f, true, col, hAlign: StringAlignment.Far);
                        return;
                    }
                    if (state.ToastIsReminder)
                    {
                        r.FillCircle(left + 16, cy, 4.5f, state.ToastAccent);
                        r.DrawTextStr("\u23F0 " + state.ToastTitle, new RectangleF(left + 26, top + 4, width - 144, height - 8), 12.0f, true, theme.TextPrimary);
                        var snoozeBtn = new RectangleF(left + width - 114, top + 8, 54, height - 16);
                        var doneBtn = new RectangleF(left + width - 54, top + 8, 44, height - 16);
                        r.FillRoundedRect(snoozeBtn, 10, Color.FromArgb(36, 255, 255, 255));
                        r.DrawTextStr("Snooze", snoozeBtn, 10.5f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.FillRoundedRect(doneBtn, 10, Color.FromArgb(235, 48, 209, 88));
                        r.DrawTextStr("Done", doneBtn, 10.5f, true, Color.FromArgb(255, 12, 12, 14), hAlign: StringAlignment.Center);

                        r.AddHitRegion("rem-snooze", snoozeBtn, () =>
                        {
                            foreach (var rem in state.Reminders)
                                if (rem.Id == state.ActiveReminderId) { rem.DueTimestampMs = ConfigManager.GetTickMs() + 600000; rem.Triggered = false; }
                            state.ToastActive = false;
                            state.ToastIsReminder = false;
                        });
                        r.AddHitRegion("rem-done", doneBtn, () =>
                        {
                            foreach (var rem in state.Reminders)
                                if (rem.Id == state.ActiveReminderId) rem.Completed = true;
                            state.ToastActive = false;
                            state.ToastIsReminder = false;
                        });
                        return;
                    }

                    string full = string.IsNullOrEmpty(state.ToastSubtitle) ? state.ToastTitle : $"{state.ToastTitle} \u00B7 {state.ToastSubtitle}";
                    bool drewToastImg = false;
                    float thumbSz = Math.Clamp(height - 8.0f, 20.0f, 30.0f);
                    var thumbRect = new RectangleF(left + 10.0f, cy - thumbSz * 0.5f, thumbSz, thumbSz);
                    lock (state.SyncRoot)
                    {
                        Bitmap toastImg = state.ToastPreviewImage;
                        if (toastImg != null)
                        {
                            using (var clipPath = RoundedRectPath(thumbRect, Math.Max(5.0f, thumbSz * 0.25f)))
                            {
                                var imgState = r.G.Save();
                                try
                                {
                                    r.G.SetClip(clipPath, CombineMode.Intersect);
                                    r.G.DrawImage(toastImg, thumbRect);
                                    drewToastImg = true;
                                }
                                catch { }
                                finally { r.G.Restore(imgState); }
                            }
                        }
                    }
                    if (drewToastImg)
                    {
                        r.DrawRoundedRect(thumbRect, Math.Max(5.0f, thumbSz * 0.25f), Color.FromArgb(90, 255, 255, 255), 0.9f);
                        r.DrawTextStr(full, new RectangleF(thumbRect.Right + 8.0f, top + 2, width - (thumbRect.Right - left) - 18.0f, height - 4), 11.4f, true, theme.TextPrimary);
                    }
                    else
                    {
                        r.FillCircle(left + 16, cy, 5.0f, state.ToastAccent);
                        r.DrawTextStr(full, new RectangleF(left + 28, top + 2, width - 26, height - 4), 11.5f, true, theme.TextPrimary);
                    }
                    return;
                }
            }

            // 3. Active Screen Recording Pill (`pill-rec`) or OBS Studio REC Pill
            if (state.IsRecordingScreen || (s.ShowObsRecPill && state.ObsRecordingActive))
            {
                long startMs = state.IsRecordingScreen ? state.RecordingStartMs : state.ObsRecordingStartMs;
                double elapsed = (ConfigManager.GetTickMs() - startMs) / 1000.0;
                r.FillCircle(left + 18, cy, 5.0f, Color.FromArgb(255, 255, 59, 48));
                string label = (state.IsRecordingScreen ? "REC " : "OBS REC ") + FormatTimeSec(elapsed);
                r.DrawTextStr(label, new RectangleF(left + 28, top, width - 92, height), 12.0f, true, theme.TextPrimary, mono: true);
                var stopBtn = new RectangleF(left + width - 58, top + 6, 48, height - 12);
                r.FillRoundedRect(stopBtn, 11, Color.FromArgb(230, 255, 59, 48));
                r.DrawTextStr("Stop", stopBtn, 11.0f, true, Color.White, hAlign: StringAlignment.Center);
                r.AddHitRegion("rec-stop", stopBtn, () =>
                {
                    if (state.IsRecordingScreen) WindowsSystemHooks.StopScreenRecording(state);
                    state.ObsRecordingActive = false;
                    state.RecSpring.SetTarget(0.0f, state.Settings.ReduceMotion);
                });
                return;
            }

            // 4. Live Volume-Reactive Mic Pill (opt-in via ShowVoiceWaveBar, never hijacks on ambient noise,
            //    auto-clears after 30s, and includes a 1-click Dismiss X button so it never gets in the way).
            long micNowMs = ConfigManager.GetTickMs();
            bool micWithinWindow = state.Sensors.MicCallStartMs <= 0 || (micNowMs - state.Sensors.MicCallStartMs) < 30_000L;
            bool showMicPill = s.ShowVoiceWaveBar &&
                               !state.MicPillDismissedForCall &&
                               state.Sensors.MicActive &&
                               micWithinWindow &&
                               !WindowsSystemHooks.IsDiscordMicApp(state.Sensors.MicAppName);
            if (showMicPill)
            {
                if (state.Sensors.MicCallStartMs <= 0) state.Sensors.MicCallStartMs = micNowMs;
                float level = state.GlobalMicMuted ? 0.0f : Math.Clamp(MathF.Pow(state.MicPeakSmoothed * 2.2f, 0.72f), 0.0f, 1.0f);
                Color dimGreen = Color.FromArgb(255, 28, 108, 56);
                Color brightGreen = Color.FromArgb(255, 118, 255, 156);
                Color micCol = state.GlobalMicMuted
                    ? Color.FromArgb(255, 255, 69, 58)
                    : LerpCol(dimGreen, brightGreen, level);

                // Volume-reactive halo + mic icon (clicking only the mic icon toggles mute)
                if (!state.GlobalMicMuted)
                {
                    r.FillCircle(left + 20.0f, cy, 9.5f + 3.5f * level, Color.FromArgb((int)(28 + 64 * level), micCol.R, micCol.G, micCol.B));
                }
                r.DrawLucideIcon("mic", left + 20.0f, cy, 14.5f, micCol, 1.9f);
                r.AddHitRegion("pill-mic-mute", new RectangleF(left + 4.0f, top, 32.0f, height), () => WindowsSystemHooks.ToggleGlobalMicMute(state));

                // Stacked elapsed timer + active app/purpose underneath
                string elapsed = FormatTimeSec(Math.Max(0.0, (micNowMs - state.Sensors.MicCallStartMs) / 1000.0));
                string micApp = string.IsNullOrWhiteSpace(state.Sensors.MicAppName) ? "Voice call" : state.Sensors.MicAppName;
                r.DrawTextStr(elapsed, new RectangleF(left + 38.0f, top + 3.0f, width - 118.0f, 19.0f), 12.2f, true, theme.TextPrimary, mono: true);
                r.DrawTextStr(micApp, new RectangleF(left + 38.0f, top + 20.0f, width - 118.0f, 16.0f), 10.0f, false, theme.TextMuted);

                // Right live voice-level bars + 1-click Dismiss (X) button
                if (state.GlobalMicMuted)
                {
                    r.DrawTextStr("Muted", new RectangleF(left + width - 86.0f, top, 52.0f, height), 10.8f, true, micCol, hAlign: StringAlignment.Far);
                }
                else
                {
                    float bx = left + width - 58.0f;
                    float[] weights = { 0.55f, 1.0f, 0.80f, 0.45f };
                    for (int b = 0; b < 4; ++b)
                    {
                        float bh = 4.0f + 13.0f * Math.Clamp(level * weights[b], 0.0f, 1.0f);
                        r.FillRoundedRect(new RectangleF(bx + b * 5.5f, cy - bh * 0.5f, 3.2f, bh), 1.6f, micCol);
                    }
                }
                var dismissBtn = new RectangleF(left + width - 26.0f, cy - 10.0f, 20.0f, 20.0f);
                r.FillCircle(dismissBtn.X + 10.0f, dismissBtn.Y + 10.0f, 8.5f, Color.FromArgb(46, 255, 255, 255));
                r.DrawLucideIcon("x", dismissBtn.X + 10.0f, dismissBtn.Y + 10.0f, 9.5f, theme.TextPrimary);
                r.AddHitRegion("pill-mic-dismiss", dismissBtn, () =>
                {
                    state.MicPillDismissedForCall = true;
                    WindowsSystemHooks.RequestUiWake();
                });
                return;
            }
            if (state.FocusTimerRunning && !state.Media.IsPlaying)
            {
                int total = Math.Max(60, state.FocusTimerTotalMin * 60);
                float frac = Math.Clamp(state.FocusTimerRemainingSec / (float)total, 0.0f, 1.0f);
                var miniRing = new RectangleF(left + 12.0f, cy - 7.5f, 15.0f, 15.0f);
                using (var tp = new Pen(Color.FromArgb(60, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.8f))
                    r.G.DrawEllipse(tp, miniRing);
                using (var pp = new Pen(theme.TextPrimary, 1.8f))
                    r.G.DrawArc(pp, miniRing, -90.0f, 360.0f * frac);
                r.FillCircle(miniRing.X + 7.5f, miniRing.Y, 1.8f, theme.TextPrimary);
                r.DrawTextStr(FormatTimeSec(state.FocusTimerRemainingSec), new RectangleF(left + 32.0f, top, 56.0f, height), 11.2f, true, theme.TextPrimary, mono: true);
                string fLabel = string.IsNullOrWhiteSpace(state.FocusTimerLabel) ? "focus" : state.FocusTimerLabel;
                r.DrawTextStr(fLabel, new RectangleF(left + width - 78.0f, top, 64.0f, height), 10.6f, false, theme.TextMuted, hAlign: StringAlignment.Far);
                return;
            }

            // 4b. Resting Pill Left Side: Real Media (ONLY if HasSession) or Resting Info Face
            if (state.Media.HasSession && (s.RestingMode == RestingInfoMode.MediaOnly || state.Media.IsPlaying))
            {
                float playT = Math.Clamp(state.PlaySpring.Value / 100.0f, 0.0f, 1.0f);
                float artSz = Math.Clamp(height - 6.0f, 13.0f, 22.0f);
                var cov = new RectangleF(left + 7, cy - artSz * 0.5f, artSz, artSz);
                RenderAnimatedMediaSquare(r, state, cov, Math.Max(2.5f, 4.0f * s.CornerRadiusScale), playT, timeSec, isResting: true);
                DateTime now = DateTime.Now;
                string clockText = s.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm");
                float fontSz = height <= 22.0f ? 9.0f : 9.8f;
                bool showLiveRestingLyric = s.ShowLyricsOnRestingNotch && !s.NotchAutoHide &&
                                            state.Media.Lyrics.Count > 0 && state.Media.ActiveLyricIndex >= 0 &&
                                            state.Media.ActiveLyricIndex < state.Media.Lyrics.Count;
                if (showLiveRestingLyric)
                {
                    // Crisp rise-up animation whenever a new lyric line arrives
                    string lyricLine = state.Media.Lyrics[state.Media.ActiveLyricIndex].Text ?? "";
                    float elapsed = Math.Max(0.0f, timeSec - state.RestingLyricChangeSec);
                    float riseT = s.ReduceMotion ? 1.0f : Math.Clamp(elapsed / 0.34f, 0.0f, 1.0f);
                    float ease = 1.0f - MathF.Pow(1.0f - riseT, 3.0f);
                    float dy = (1.0f - ease) * 10.0f;
                    float prevOp = r.Opacity;
                    var clipRect = new RectangleF(left + artSz + 10, top, Math.Max(48, width - artSz - 52), height);
                    var lyrState = r.G.Save();
                    try
                    {
                        r.G.SetClip(clipRect, CombineMode.Intersect);
                        r.Opacity = prevOp * Math.Clamp(0.15f + 0.85f * ease, 0.0f, 1.0f);
                        r.DrawTextStr(lyricLine, new RectangleF(clipRect.X, clipRect.Y + dy, clipRect.Width, clipRect.Height),
                            10.4f, true, Color.FromArgb(255, 250, 250, 252), hAlign: StringAlignment.Center);
                    }
                    finally
                    {
                        r.Opacity = prevOp;
                        r.G.Restore(lyrState);
                    }
                }
                else if (s.ShowSongTitleInClosedPill && !string.IsNullOrEmpty(state.Media.Title))
                {
                    float titleW = s.ShowIdleClock ? Math.Max(32, width - artSz - 94) : Math.Max(32, width - artSz - 52);
                    r.DrawTextStr(state.Media.Title, new RectangleF(left + artSz + 12, top, titleW, height), fontSz, false, Color.FromArgb(255, 244, 242, 238), hAlign: StringAlignment.Near);
                    if (s.ShowIdleClock)
                        r.DrawTextStr(clockText, new RectangleF(left + width - 78, top, 40, height), fontSz, true, Color.FromArgb(200, 230, 228, 224), hAlign: StringAlignment.Far);
                }
                else if (s.RestingMode == RestingInfoMode.Time && s.ShowIdleClock)
                {
                    r.DrawTextStr(clockText, new RectangleF(left + artSz + 12, top, Math.Max(36, width - artSz - 52), height), fontSz, true, Color.FromArgb(255, 244, 242, 238), hAlign: StringAlignment.Center);
                }
            }
            else
            {
                DateTime now = DateTime.Now;
                string timeStr = s.ShowIdleClock ? (s.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm tt")) : "";
                string infoText = s.RestingMode switch
                {
                    RestingInfoMode.Date => now.ToString("ddd, MMM d"),
                    RestingInfoMode.Weather => $"{((now.Hour < 6 || now.Hour >= 19) ? "\u263D" : "\u2600")} {s.WeatherTempC}\u00B0",
                    RestingInfoMode.Battery => WindowsSystemHooks.HasBattery
                        ? $"\u26A1 {state.Telemetry.BatteryPercent}%"
                        : now.ToString("ddd, MMM d"),
                    RestingInfoMode.CpuTemp => $"CPU {(int)state.Telemetry.CpuPercent}% \u00B7 RAM {(int)state.Telemetry.RamPercent}%",
                    RestingInfoMode.NextEvent => string.IsNullOrWhiteSpace(s.UpcomingMeetingTitle) ? timeStr : s.UpcomingMeetingTitle,
                    RestingInfoMode.PixelPet => ((int)(timeSec * 2) % 2 == 0) ? "(\u2022\u03C9\u2022)" : "(^\u03C9^)",
                    RestingInfoMode.Time => timeStr,
                    _ => timeStr // MediaOnly idle: show crisp live clock (or blank if user hid Idle Clock)
                };
                if (!string.IsNullOrEmpty(infoText))
                {
                    float fontSz = height <= 22.0f ? 9.2f : 10.2f;
                    r.DrawTextStr(infoText, new RectangleF(left + 14, top, Math.Max(40, width - 54), height), fontSz, true, theme.TextPrimary, mono: s.RestingMode == RestingInfoMode.MediaOnly || s.RestingMode == RestingInfoMode.Time);
                }
            }
            if (state.Sensors.CamActive || state.Sensors.ScreenActive)
            {
                Color dotCol = Color.FromArgb(255, 255, 159, 10);
                r.FillCircle(left + width - 48, cy, 3.8f, dotCol);
                string app = state.Sensors.CamAppName;
                r.DrawTextStr(app, new RectangleF(left + 40, top, width - 94, height), 10.5f, false, dotCol, mono: true, hAlign: StringAlignment.Far);
            }

            // 6. Right side: ALWAYS the four-column visualizer.
            // Color: music's dominant color when a media session exists, else theme accent.
            // State: 4 resting squares along the bottom when idle or paused; smooth staggered
            // 4-bar motion while audio plays so all 4 never peg at the top or rest together.
            {
                float right = left + width - 10.0f;
                bool hasLiveAudio = state.AudioPeakSmoothed > 0.014f;
                bool playing = (state.Media.HasSession && state.Media.IsPlaying) || hasLiveAudio;
                // High-legibility pastel/luminous album tint so the 4-column pixel visualizer is ALWAYS readable
                Color rawVis = state.Media.HasSession ? state.Media.DominantColor : theme.Accent;
                Color baseVis = state.Media.HasSession
                    ? AlbumArtistTint(rawVis, Color.FromArgb(255, 196, 206, 255))
                    : rawVis;
                // Guarantee bright contrast (>= 175 average brightness) over the blurred album color wash
                if (state.Media.HasSession && (baseVis.R + baseVis.G + baseVis.B) < 510)
                {
                    baseVis = Color.FromArgb(255,
                        Math.Min(255, baseVis.R + 70),
                        Math.Min(255, baseVis.G + 70),
                        Math.Min(255, baseVis.B + 78));
                }
                Color visCol = Color.FromArgb((int)Math.Clamp(r.Opacity * 255.0f, 0, 255),
                    baseVis.R, baseVis.G, baseVis.B);
                using var visBrush = new SolidBrush(visCol);
                for (int i = 0; i < 4; ++i)
                {
                    float lvl = 0.0f;
                    if (!playing && !s.ReduceMotion)
                    {
                        // Idle: a slow staggered breathing keeps the resting pill alive
                        // without pretending any audio is playing.
                        float breath = 0.5f + 0.5f * MathF.Sin(timeSec * 1.5f - i * 0.7f);
                        lvl = 0.14f + 0.30f * breath;
                    }
                    if (playing)
                    {
                        if (s.ReduceMotion)
                        {
                            lvl = i switch { 0 => 0.42f, 1 => 0.74f, 2 => 0.56f, _ => 0.34f };
                        }
                        else
                        {
                            // Staggered quadrature phases so at least one bar is mid/high and one is low,
                            // never all 4 touching the ceiling and never all 4 resting while audio plays.
                            float phaseA = timeSec * (3.4f + i * 0.62f) + i * 1.57f;
                            float phaseB = timeSec * (2.1f + (3 - i) * 0.48f) + i * 2.25f;
                            float wave = 0.5f + 0.32f * MathF.Sin(phaseA) + 0.18f * MathF.Cos(phaseB);
                            float energy = hasLiveAudio
                                ? Math.Clamp(0.74f + MathF.Min(0.24f, state.AudioPeakSmoothed * 0.55f), 0.74f, 0.98f)
                                : 0.80f;
                            float maxCap = i switch { 0 => 0.78f, 1 => 0.90f, 2 => 0.84f, _ => 0.72f };
                            lvl = Math.Clamp((0.24f + 0.62f * wave) * energy, 0.24f, maxCap);
                        }
                    }

                    if (s.Visualizer == VisualizerStyle.Pixels)
                    {
                        float cell = height <= 22.0f ? 2.2f : 3.0f;
                        float gap = height <= 22.0f ? 1.0f : 1.5f;
                        int count = playing ? Math.Clamp((int)MathF.Round(lvl * 4.0f), 1, 4)
                                            : Math.Clamp((int)MathF.Round(lvl * 4.0f), 1, 2);
                        float bx = right - (4 - i) * (cell + 2.2f);
                        float bottom = cy + (4 * (cell + gap) - gap) * 0.5f;
                        for (int p = 0; p < count; ++p)
                            r.G.FillRectangle(visBrush, bx, bottom - (p + 1) * cell - p * gap, cell, cell);
                    }
                    else
                    {
                        float maxBarH = height <= 22.0f ? 11.5f : 15.5f;
                        float bh = Math.Max(3.0f, maxBarH * lvl);
                        float bx = right - (4 - i) * 5.6f;
                        float by = playing ? (cy - bh * 0.5f) : (cy + maxBarH * 0.34f - (bh - 2.6f));
                        r.FillRoundedRect(new RectangleF(bx, by, 2.8f, bh), 1.4f, visCol);
                    }
                }
            }
        }

        // Extra width the active language needs on top of an English width. English
        // returns 0, so an English surface keeps its exact pixel size.
        private static float TranslatedExtra(
            LiquidGlassRenderer r, GlobalAppState state, string english, float fontSizeDip, bool bold)
        {
            float en = MeasureButtonWidth(r, state, english, fontSizeDip, bold, 0.0f, 0.0f, 400.0f);
            float tr = MeasureButtonWidth(r, state, Localization.T(english), fontSizeDip, bold, 0.0f, 0.0f, 400.0f);
            return Math.Max(0.0f, tr - en);
        }

        private static float MeasureButtonWidth(
            LiquidGlassRenderer r, GlobalAppState state, string text, float fontSizeDip,
            bool bold, float horizontalPad, float minW, float maxW)
        {
            float scale = Math.Clamp(state.Settings.TextScale, 0.85f, 1.5f) *
                          Math.Clamp(r.TextScaleMultiplier, 0.72f, 2.2f);
            float measured = minW;
            try
            {
                using var f = UiFonts.Get(Math.Max(7.5f, fontSizeDip * scale), bold, mono: false);
                measured = r.G.MeasureString(text ?? "", f, int.MaxValue, StringFormat.GenericTypographic).Width + horizontalPad;
            }
            catch { }
            return Math.Clamp(measured, minW, Math.Max(minW, maxW));
        }

        private static void RenderTopTabBar(
            LiquidGlassRenderer r, GlobalAppState state,
            float cardLeft, float cardTop, float cardWidth, ThemeSpec theme, Action onOpenSettings)
        {
            string[] icons = { "music", "globe", "bell", "message-circle", "folder", "clipboard", "layout-grid", "sliders-horizontal", "grip-horizontal", "headphones", "smartphone", "terminal", "github", "chatgpt", "cpu", "discord", "file-text", "image", "zap" };
            var order = state.Settings.PanelOrder;
            int actualCount = order?.Count ?? 0;
            var pinnedWidgets = state.Settings.PinnedNotchWidgets;
            if (pinnedWidgets != null) pinnedWidgets.RemoveAll(w => !GlobalAppState.IsWidgetPinnableToNotch(w));
            int pinnedCount = pinnedWidgets?.Count ?? 0;
            int totalTabs = Math.Max(1, actualCount + pinnedCount);
            // Keep top tab bar icons a steady, consistent size regardless of how wide
            // Terminal or GitHub expands the card (only the menu body should grow!).
            float userIconScale = Math.Clamp(state.Settings.TabIconSizePercent / 100.0f, 0.70f, 1.60f);
            float iconScale = Math.Clamp(userIconScale, 0.72f, 1.50f);
            float maxRowW = Math.Max(80.0f, cardWidth - 46.0f);
            float desiredSpacing = 22.0f * iconScale;
            float spacing = Math.Clamp(maxRowW / totalTabs, 12.0f, Math.Max(21.0f, desiredSpacing));
            float tabHitW = Math.Clamp(spacing, 12.0f, 34.0f);
            float tabStart = Math.Max(18.0f, cardWidth * 0.5f - (totalTabs * spacing + 10.0f) * 0.5f);
            float tabY = cardTop + 13.0f;
            float gearX = Math.Min(cardLeft + cardWidth - 16.0f, cardLeft + tabStart + totalTabs * spacing + 10.0f);
            bool inDiscordVc = state.Discord.InVoice && !string.IsNullOrWhiteSpace(state.Discord.ChannelName);
            bool showMicDot = state.Settings.ShowMicIndicatorDot && (state.Sensors.MicActive || inDiscordVc) && tabStart > 28.0f;

            // Top-left active mic / Discord VC status indicator (shows live VC name right next to the dot!)
            if (showMicDot)
            {
                Color micDotCol = (state.GlobalMicMuted || (inDiscordVc && state.Discord.SelfMute))
                    ? Color.FromArgb(255, 255, 69, 58)
                    : (inDiscordVc && state.Discord.SelfDeaf
                        ? Color.FromArgb(255, 255, 214, 10)
                        : Color.FromArgb(255, 48, 209, 88));
                var micDotRect = new RectangleF(cardLeft + 12.0f, tabY - 7.0f, 14.0f, 14.0f);
                r.FillCircle(micDotRect.X + 7.0f, micDotRect.Y + 7.0f, 4.2f, micDotCol);

                if (inDiscordVc)
                {
                    float availVcW = Math.Max(0.0f, (cardLeft + tabStart - 10.0f) - (micDotRect.Right + 3.0f));
                    if (availVcW >= 34.0f)
                    {
                        string vcLabel = EndEllipsis(state.Discord.ChannelName.Trim(), Math.Max(5, (int)(availVcW / 6.2f)));
                        float pillW = Math.Min(availVcW, Math.Max(34.0f, vcLabel.Length * 6.0f + 12.0f));
                        var vcPill = new RectangleF(micDotRect.Right + 2.0f, tabY - 8.5f, pillW, 17.0f);
                        r.FillRoundedRect(vcPill, 8.5f, Color.FromArgb(34, micDotCol.R, micDotCol.G, micDotCol.B));
                        r.DrawRoundedRect(vcPill, 8.5f, Color.FromArgb(80, micDotCol.R, micDotCol.G, micDotCol.B), 0.9f);
                        r.DrawTextStr(vcLabel, new RectangleF(vcPill.X + 5.0f, vcPill.Y, vcPill.Width - 10.0f, vcPill.Height),
                            8.6f, true, theme.TextPrimary);
                        r.AddHitRegion("top-vc-pill", new RectangleF(micDotRect.X, vcPill.Y, vcPill.Right - micDotRect.X, vcPill.Height),
                            () => state.SelectPanel(PanelId.Discord));
                    }
                    else
                    {
                        r.AddHitRegion("top-mic-dot", micDotRect, () => state.SelectPanel(PanelId.Discord));
                    }
                }
                else
                {
                    r.AddHitRegion("top-mic-dot", micDotRect, () => WindowsSystemHooks.ToggleGlobalMicMute(state));
                }

                if (r.IsHovered(micDotRect, state.PointerDipX, state.PointerDipY))
                {
                    string app = inDiscordVc
                        ? $"Discord VC · {state.Discord.ChannelName}"
                        : (string.IsNullOrWhiteSpace(state.Sensors.MicAppName) ? "Microphone active" : $"Microphone, {state.Sensors.MicAppName}");
                    float tipW = Math.Clamp(app.Length * 6.4f + 18.0f, 100.0f, 210.0f);
                    var tipRect = new RectangleF(cardLeft + 12.0f, tabY + 11.0f, tipW, 20.0f);
                    r.FillRoundedRect(tipRect, 10.0f, Color.FromArgb(242, 22, 22, 25));
                    r.DrawRoundedRect(tipRect, 10.0f, Color.FromArgb(72, micDotCol.R, micDotCol.G, micDotCol.B), 1.0f);
                    r.DrawTextStr(app, tipRect, 9.2f, true, Color.White, hAlign: StringAlignment.Center);
                }
            }

            for (int i = 0; i < actualCount; ++i)
            {
                PanelId pid = order[i];
                float cx = cardLeft + tabStart + i * spacing;
                bool isActive = state.ActivePanel == pid && string.IsNullOrEmpty(state.ActivePinnedWidgetId);
                int idx = Math.Clamp((int)pid, 0, icons.Length - 1);
                // paper(1) active, paper(.4) at rest: Geist's own paper colour, not a blend
                Color iconCol = isActive
                    ? theme.TextPrimary
                    : Color.FromArgb(102, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B);
                float tabIconSz = Math.Clamp(15.0f * iconScale, 11.5f, Math.Min(23.0f, spacing - 2.5f));
                if (icons[idx] == "discord") tabIconSz *= 0.84f;
                r.DrawLucideIcon(icons[idx], cx, tabY, tabIconSz, iconCol, 1.75f);

                if (isActive)
                {
                    // a 2.64 DIP square, not a dot
                    using (var dotBrush = new SolidBrush(theme.Accent))
                        r.G.FillRectangle(dotBrush, cx - 1.32f, tabY + 6.0f + 3.84f, 2.64f, 2.64f);
                }
                if (pid == PanelId.Chat && state.Settings.StreamChatEnabled)
                {
                    r.FillCircle(cx + 5.5f, tabY - 5.0f, 2.6f, Color.FromArgb(255, 255, 59, 48));
                }
                if (pid == PanelId.Notifications)
                {
                    bool needsInput = state.Agents.Exists(a => a.NeedsInput);
                    bool almostDone = state.Agents.Exists(a => a.IsAlmostDone);
                    if (needsInput) r.FillCircle(cx + 5.5f, tabY - 5.0f, 2.8f, Color.FromArgb(255, 255, 159, 10));
                    else if (almostDone) r.FillCircle(cx + 5.5f, tabY - 5.0f, 2.8f, Color.FromArgb(255, 48, 209, 88));
                }

                r.AddHitRegion($"tab-{idx}", new RectangleF(cx - tabHitW * 0.5f, cardTop + 2.0f, tabHitW, 25.0f), () =>
                {
                    state.ShowCalendarInIsland = false;
                    state.SelectPanel(pid);
                });
            }

            // Dedicated top-bar icon tabs for widgets the user pinned to the top of the notch
            for (int pi = 0; pi < pinnedCount; ++pi)
            {
                string wid = pinnedWidgets[pi];
                float cx = cardLeft + tabStart + (actualCount + pi) * spacing;
                bool isActive = state.ActivePanel == PanelId.Widgets &&
                                string.Equals(state.ActivePinnedWidgetId, wid, StringComparison.OrdinalIgnoreCase);
                Color iconCol = isActive
                    ? theme.TextPrimary
                    : Color.FromArgb(118, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B);
                float tabIconSz = Math.Clamp(14.5f * iconScale, 11.5f, Math.Min(22.0f, spacing - 2.5f));
                r.DrawLucideIcon(GetWidgetIconName(wid), cx, tabY, tabIconSz, iconCol, 1.75f);

                if (isActive)
                {
                    using (var dotBrush = new SolidBrush(theme.Accent))
                        r.G.FillRectangle(dotBrush, cx - 1.32f, tabY + 6.0f + 3.84f, 2.64f, 2.64f);
                }

                string capWid = wid;
                r.AddHitRegion($"pinw-{capWid}", new RectangleF(cx - tabHitW * 0.5f, cardTop + 2.0f, tabHitW, 25.0f), () =>
                {
                    state.SelectPinnedWidget(capWid);
                });
            }

            // divider, then the gear, scaling smoothly with the top icons
            float gearSz = Math.Clamp(14.2f * iconScale, 12.0f, 21.0f);
            using (var divBrush = new SolidBrush(Color.FromArgb(46, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B)))
                r.G.FillRectangle(divBrush, gearX - 16.5f, tabY - 5.4f, 1.0f, 10.8f);
            r.DrawLucideIcon("settings", gearX, tabY, gearSz,
                Color.FromArgb(102, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
            r.AddHitRegion("tab-settings", new RectangleF(gearX - 11.0f, cardTop + 2.0f, 22.0f, 25.0f), onOpenSettings);

            if (state.IsRecordingScreen)
            {
                var stopRec = new RectangleF(cardLeft + cardWidth - 58.0f, tabY - 9.0f, 44.0f, 18.0f);
                r.FillRoundedRect(stopRec, 9.0f, Color.FromArgb(235, 255, 59, 48));
                r.DrawTextStr("\u25CF Stop", stopRec, 9.5f, true, Color.White, hAlign: StringAlignment.Center);
                r.AddHitRegion("tab-stop-rec", stopRec, () =>
                {
                    state.IsRecordingScreen = false;
                    state.RecSpring.SetTarget(0.0f, state.Settings.ReduceMotion);
                });
            }
        }

        private static bool IsNotchAiName(string appName)
        {
            string key = (appName ?? "").Trim().ToLowerInvariant();
            return key == "notchai" || key == "notch ai" || key.Contains("notchai") || key.Contains("notch ai");
        }

        private static bool IsAgentStatusColor(Color c)
        {
            // Finished green (48,209,88), awaiting input yellow (255,214,10)/(255,159,10), stopped red (255,69,58)
            bool isGreen = c.R == 48 && c.G == 209 && c.B == 88;
            bool isYellow = (c.R == 255 && c.G == 214 && c.B == 10) || (c.R == 255 && c.G == 159 && c.B == 10);
            bool isRed = c.R == 255 && c.G == 69 && c.B == 58;
            return isGreen || isYellow || isRed;
        }

        // Coding-agent CLIs usually run inside Windows Terminal or as an npm shim, so the
        // shell often has no icon to hand back. Draw their own mark instead of a plain bell.
        private static bool TryDrawAgentBadge(LiquidGlassRenderer r, string appName, RectangleF rect)
        {
            string key = (appName ?? "").Trim().ToLowerInvariant();
            if (key.Length == 0) return false;
            float cx = rect.X + rect.Width * 0.5f;
            float cy = rect.Y + rect.Height * 0.5f;
            float rad = Math.Max(6.0f, rect.Width * 0.28f);

            if (IsNotchAiName(key))
            {
                // Notch AI: crisp geometric white 'N' mark on a green rounded background
                using (var bgPath = RoundedRectPath(rect, rad))
                using (var bgGrad = new LinearGradientBrush(
                    rect,
                    Color.FromArgb(Math.Clamp((int)(255 * r.Opacity), 0, 255), 52, 214, 94),
                    Color.FromArgb(Math.Clamp((int)(255 * r.Opacity), 0, 255), 32, 174, 70),
                    90.0f))
                {
                    r.G.FillPath(bgGrad, bgPath);
                }
                float hw = rect.Width * 0.21f;
                float hh = rect.Height * 0.24f;
                float stroke = Math.Max(2.2f, rect.Width * 0.085f);
                using (var nPath = new GraphicsPath())
                {
                    nPath.AddLine(cx - hw, cy + hh, cx - hw, cy - hh);
                    nPath.AddLine(cx - hw, cy - hh, cx + hw, cy + hh);
                    nPath.AddLine(cx + hw, cy + hh, cx + hw, cy - hh);
                    using var nPen = new Pen(Color.FromArgb(Math.Clamp((int)(255 * r.Opacity), 0, 255), 255, 255, 255), stroke)
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round,
                        LineJoin = LineJoin.Round
                    };
                    r.G.DrawPath(nPen, nPath);
                }
                return true;
            }

            if (key.Contains("claude"))
            {
                r.FillRoundedRect(rect, 10.0f, Color.FromArgb(255, 217, 119, 87));
                float ray = rect.Width * 0.27f;
                for (int i = 0; i < 4; ++i)
                {
                    float a = i * MathF.PI / 4.0f;
                    float dx = MathF.Cos(a) * ray;
                    float dy = MathF.Sin(a) * ray;
                    r.DrawLine(cx - dx, cy - dy, cx + dx, cy + dy, Color.FromArgb(255, 255, 246, 241), 2.0f);
                }
                return true;
            }

            if (key.Contains("gemini"))
            {
                // Official Google Gemini 4-point sparkle star on deep indigo tile
                r.FillRoundedRect(rect, 10.0f, Color.FromArgb(255, 20, 24, 42));
                float arm = rect.Width * 0.31f;
                float mid = arm * 0.24f;
                var pts = new[]
                {
                    new PointF(cx, cy - arm),
                    new PointF(cx + mid, cy - mid),
                    new PointF(cx + arm, cy),
                    new PointF(cx + mid, cy + mid),
                    new PointF(cx, cy + arm),
                    new PointF(cx - mid, cy + mid),
                    new PointF(cx - arm, cy),
                    new PointF(cx - mid, cy - mid)
                };
                using var gp = new GraphicsPath();
                gp.AddPolygon(pts);
                using var gb = new LinearGradientBrush(rect, Color.FromArgb(255, 66, 133, 244), Color.FromArgb(255, 217, 101, 112), 45.0f);
                r.G.FillPath(gb, gp);
                return true;
            }

            if (key.Contains("antigravity"))
            {
                // Google Antigravity stylized blue-violet orbital 'A' chevron mark
                r.FillRoundedRect(rect, 10.0f, Color.FromArgb(255, 16, 18, 28));
                float sz = rect.Width * 0.28f;
                using var gp = new GraphicsPath();
                gp.AddLine(cx - sz, cy + sz * 0.9f, cx, cy - sz * 1.05f);
                gp.AddLine(cx, cy - sz * 1.05f, cx + sz, cy + sz * 0.9f);
                using var ap = new Pen(Color.FromArgb(255, 104, 168, 255), 2.4f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };
                r.G.DrawPath(ap, gp);
                r.DrawLine(cx - sz * 0.55f, cy + sz * 0.35f, cx + sz * 0.55f, cy + sz * 0.10f, Color.FromArgb(255, 168, 128, 255), 2.0f);
                return true;
            }

            if (key.Contains("codex") || key.Contains("chatgpt"))
            {
                r.FillRoundedRect(rect, 10.0f, Color.FromArgb(255, 16, 17, 20));
                r.DrawLucideIcon("chatgpt", cx, cy, rect.Width * 0.56f, Color.FromArgb(255, 244, 244, 246), 1.5f);
                return true;
            }

            if (key.Contains("freebuff") || key.Contains("free buff") || key.Contains("free-buff"))
            {
                r.FillRoundedRect(rect, 10.0f, Color.FromArgb(255, 16, 26, 22));
                r.DrawLucideIcon("zap", cx, cy, rect.Width * 0.56f, Color.FromArgb(255, 48, 209, 88), 1.7f);
                return true;
            }

            return false;
        }

        private static void RenderActiveTabBody(
            LiquidGlassRenderer r, GlobalAppState state,
            float left, float top, float width, float height,
            ThemeSpec theme, float timeSec, Action<WidgetType> onToggleDesktopWidget)
        {
            var s = state.Settings;
            float prevOp = r.Opacity;
            float bodyTop = top + 32.0f;
            float bodyLeft = left + 18.0f;
            float bodyW = width - 36.0f;

            switch (state.ShownPanel)
            {
                case PanelId.Music:
                {
                    float playT = Math.Clamp(state.PlaySpring.Value / 100.0f, 0.0f, 1.0f);
                    float morphT = Math.Clamp(state.MorphEase, 0.0f, 1.0f);
                    float L = left;
                    float x0 = L + width - 146.0f;

                    // Adaptive high-contrast ink: when album colors paint the card (e.g., purple/dark covers),
                    // NEVER draw black playback/audio controls on top of a colored/dark backdrop.
                    bool albumBgActive = s.CardBackground == CardBackgroundMode.AlbumColours && state.Media.HasSession;
                    bool forceLightInk = albumBgActive || !theme.IsLight;
                    Color musicInk = forceLightInk ? Color.FromArgb(255, 248, 247, 244) : Color.FromArgb(255, 14, 14, 16);
                    Color musicMuted = forceLightInk ? Color.FromArgb(215, 238, 236, 232) : Color.FromArgb(200, 56, 56, 62);
                    ThemeSpec musicTheme = new ThemeSpec
                    {
                        Name = theme.Name,
                        Fill = theme.Fill,
                        Edge = theme.Edge,
                        Accent = forceLightInk ? Color.FromArgb(255, 255, 255, 255) : theme.Accent,
                        TextPrimary = musicInk,
                        TextMuted = musicMuted,
                        TextFaint = musicMuted,
                        DefaultBar = theme.DefaultBar,
                        IsGlass = theme.IsGlass,
                        IsLight = !forceLightInk
                    };

                    // cover: 74 DIP, scaled to 63.6 and dimmed by 45% when paused, smooth directional swoosh on track change
                    ComputeCoverSwoosh(state, timeSec, out float swooshX, out float swooshScale, out float swooshFade);
                    float coverScale = (1.0f - 0.14f * (1.0f - playT)) * swooshScale;
                    float coverW = 74.0f * coverScale;
                    float coverH = 74.0f * coverScale;
                    var covRect = new RectangleF(L + 59.0f + swooshX - coverW * 0.5f, top + 69.0f - coverH * 0.5f, coverW, coverH);
                    float savedCovOp = r.Opacity;
                    r.Opacity = savedCovOp * Math.Clamp(swooshFade, 0.0f, 1.0f);
                    RenderAnimatedMediaSquare(r, state, covRect, 14.0f * s.CornerRadiusScale, playT, timeSec, isResting: false);
                    float dim = state.Media.HasSession ? 0.45f * (1.0f - playT) : 0.0f;
                    if (dim > 0.002f)
                        r.FillRoundedRect(covRect, 14.0f * s.CornerRadiusScale, Color.FromArgb((int)(255 * dim), 0, 0, 0));
                    r.Opacity = savedCovOp;

                    // Source badge: the playing app's real icon (Spotify, YouTube,
                    // Media Player, etc.), ringed in the card colour. Falls back to
                    // the music glyph when the source has no resolvable icon.
                    Color strong = state.Media.HasSession ? state.Media.DominantColor : theme.Accent;
                    float bs = 1.0f - 0.15f * (1.0f - playT), bw = 24.0f * bs;
                    float bx = L + 96.0f + 7.0f * bs - bw, by = top + 106.0f + 7.0f * bs - bw;
                    r.FillRoundedRect(new RectangleF(bx - 2.5f, by - 2.5f, bw + 5.0f, bw + 5.0f), 8.0f * bs + 2.5f, theme.Fill);
                    Bitmap sourceIcon = state.Media.HasSession ? state.Media.SourceAppIcon : null;
                    bool drewSourceIcon = false;
                    if (sourceIcon != null)
                    {
                        // Transparent badge blending cleanly into the dark notch (no solid white box)
                        try
                        {
                            float iconPad = 1.5f * bs;
                            r.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            r.G.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            r.G.DrawImage(sourceIcon, bx + iconPad, by + iconPad, bw - iconPad * 2.0f, bw - iconPad * 2.0f);
                            drewSourceIcon = true;
                        }
                        catch { }
                    }
                    if (!drewSourceIcon)
                    {
                        r.FillRoundedRect(new RectangleF(bx, by, bw, bw), 8.0f * bs, strong);
                        r.DrawLucideIcon("music", bx + bw * 0.5f, by + bw * 0.5f, 14.0f * bs, ThemeSpec.AdaptiveInkForBackground(strong));
                    }

                    // title (600 16, gliding marquee when long) and artist (400 13, crisp contrast)
                    ComputeSwapShift(state, timeSec, out float swShift, out float swFade);
                    string dispTitle = state.Media.HasSession ? state.Media.Title : "Nothing playing";
                    string dispSub = state.Media.HasSession
                        ? state.Media.Artist
                        : "Play music or video";
                    float textX = L + 112.0f, textW = Math.Max(120.0f, x0 - textX - 10.0f);
                    float savedTextOp = r.Opacity;
                    r.Opacity = savedTextOp * Math.Clamp(swFade, 0.0f, 1.0f);
                    Color titleCol = state.Media.HasSession ? musicInk : musicMuted;
                    Color artistCol = state.Media.HasSession
                        ? (albumBgActive ? Color.FromArgb(230, 245, 242, 250) : AlbumArtistTint(state.Media.DominantColor, musicMuted))
                        : musicMuted;

                    var titleRect = new RectangleF(textX, top + 60.0f - 18.0f + swShift, textW, 26.0f);
                    using (var measureFont = UiFonts.Get(16.0f * r.TextScaleMultiplier, bold: true, mono: false))
                    {
                        float titleW = r.G.MeasureString(dispTitle, measureFont, 2000, StringFormat.GenericTypographic).Width;
                        if (titleW > textW && !s.ReduceMotion && state.Media.HasSession)
                        {
                            float gap = 22.0f;
                            float runSec = (titleW + gap) / 30.0f;
                            float k = state.MarqueeSec % (3.0f + runSec);
                            float dx = k < 3.0f ? 0.0f : (k - 3.0f) * 30.0f;
                            Region oldClip = r.G.Clip;
                            r.G.SetClip(titleRect, CombineMode.Intersect);
                            r.DrawTextStr(dispTitle, new RectangleF(textX - dx, titleRect.Y, titleW + 16.0f, 26.0f), 16.0f, true, titleCol);
                            r.DrawTextStr(dispTitle, new RectangleF(textX - dx + titleW + gap, titleRect.Y, titleW + 16.0f, 26.0f), 16.0f, true, titleCol);
                            r.G.Clip = oldClip;
                        }
                        else
                        {
                            r.DrawTextStr(dispTitle, titleRect, 16.0f, true, titleCol);
                        }
                    }
                    r.DrawTextStr(dispSub, new RectangleF(textX, top + 80.0f - 15.0f + swShift, textW, 22.0f), 13.0f, false, artistCol);
                    r.Opacity = savedTextOp;

                    // previous | play/pause | next, with soft hover squares & adaptive contrast ink
                    var prevBtn = new RectangleF(x0, top + 52.0f, 36.0f, 36.0f);
                    var playBtn = new RectangleF(x0 + 40.0f, top + 46.0f, 48.0f, 48.0f);
                    var nextBtn = new RectangleF(x0 + 92.0f, top + 52.0f, 36.0f, 36.0f);
                    float prevHov = EaseHover(state, "m-prev", r.IsHovered(prevBtn, state.PointerDipX, state.PointerDipY));
                    float playHov = EaseHover(state, "m-play", r.IsHovered(playBtn, state.PointerDipX, state.PointerDipY));
                    float nextHov = EaseHover(state, "m-next", r.IsHovered(nextBtn, state.PointerDipX, state.PointerDipY));
                    if (prevHov > 0.003f) r.FillRoundedRect(prevBtn, 12.0f, Color.FromArgb((int)(52 * prevHov), 255, 255, 255));
                    if (playHov > 0.003f) r.FillRoundedRect(playBtn, 16.0f, Color.FromArgb((int)(52 * playHov), 255, 255, 255));
                    if (nextHov > 0.003f) r.FillRoundedRect(nextBtn, 12.0f, Color.FromArgb((int)(52 * nextHov), 255, 255, 255));
                    float prevNudge = KickNudge(state.PrevKickSec, timeSec, s.ReduceMotion);
                    float nextNudge = KickNudge(state.NextKickSec, timeSec, s.ReduceMotion);
                    float playNudge = KickNudge(state.PlayKickSec, timeSec, s.ReduceMotion);
                    float playScale = (state.PlayButtonPressed || playNudge > 0.3f) ? 0.88f : 1.0f;
                    DrawSolidSkip(r, x0 + 18.0f - prevNudge * 7.0f, top + 70.0f, 20.0f, musicInk, back: true);
                    DrawSolidSkip(r, x0 + 110.0f + nextNudge * 7.0f, top + 70.0f, 20.0f, musicInk, back: false);
                    DrawPlayPauseGlyph(r, x0 + 64.0f, top + 70.0f, 30.0f * playScale, musicInk, morphT);
                    r.AddHitRegion("m-prev", prevBtn, () =>
                    {
                        state.PrevKickSec = timeSec;
                        state.SwapAtSec = timeSec;
                        state.SwapDir = -1;
                        state.MarqueeSec = 0.0f;
                        WindowsSystemHooks.MediaPreviousTrack(state);
                    });
                    r.AddHitRegion("m-play", playBtn, () =>
                    {
                        state.PlayButtonPressed = true;
                        state.PlayKickSec = timeSec;
                        WindowsSystemHooks.MediaTogglePlayPause(state);
                    });
                    r.AddHitRegion("m-next", nextBtn, () =>
                    {
                        state.NextKickSec = timeSec;
                        state.SwapAtSec = timeSec;
                        state.SwapDir = 1;
                        state.MarqueeSec = 0.0f;
                        WindowsSystemHooks.MediaNextTrack(state);
                    });

                    // progress bar spanning full card width with adaptive high-contrast ink
                    float progW = width - 44.0f;
                    float prog = (state.Media.HasSession && state.Media.DurationSec > 0.1)
                        ? (float)(state.Media.PositionSec / state.Media.DurationSec) : 0.0f;
                    RenderProgressBar(r, state, L + 22.0f, top + 124.0f, progW, prog, musicTheme, timeSec);
                    Color timeCol = Color.FromArgb(205, musicInk.R, musicInk.G, musicInk.B);
                    r.DrawTextStr(FormatTimeSec(state.Media.PositionSec), new RectangleF(L + 22.0f, top + 138.0f, 64.0f, 18.0f), 11.0f, false, timeCol, mono: true);
                    double remain = Math.Max(0.0, state.Media.DurationSec - state.Media.PositionSec);
                    r.DrawTextStr("-" + FormatTimeSec(remain), new RectangleF(L + width - 86.0f, top + 138.0f, 64.0f, 18.0f), 11.0f, false, timeCol, mono: true, hAlign: StringAlignment.Far);

                    // volume + Loop + Lyrics + Palette cleanly laid out 10 DIP below the seek bar
                    bool isLocalMedia = IsLocalMediaFile(state.Media);
                    if (isLocalMedia && state.ShowLyricsInIsland) state.ShowLyricsInIsland = false;

                    float vx = L + 86.0f;
                    var muteBtn = new RectangleF(vx - 3.0f, top + 138.0f, 24.0f, 22.0f);
                    float muteHov = EaseHover(state, "m-mute", r.IsHovered(muteBtn, state.PointerDipX, state.PointerDipY));
                    bool muted = state.MasterOutputMuted;
                    float level = muted ? 0.0f : Math.Clamp(state.MasterVolume / 100.0f, 0.0f, 1.0f);
                    r.DrawLucideIcon(level <= 0.001f ? "volume-x" : level > 0.5f ? "volume-2" : "volume1",
                        vx + 9.0f, top + 149.0f, 15.0f,
                        Color.FromArgb((int)((0.78f + 0.22f * muteHov) * 255), musicInk.R, musicInk.G, musicInk.B));
                    Color sliderCol = ResolveMusicSliderColor(state, theme);
                    var volTrack = new RectangleF(vx + 24.0f, top + 140.0f, 76.0f, 18.0f);
                    float vk = EaseHover(state, "m-vol", r.IsHovered(volTrack, state.PointerDipX, state.PointerDipY));
                    float vh = 3.2f + 3.0f * vk;
                    r.FillRoundedRect(new RectangleF(vx + 24.0f, top + 149.0f - vh * 0.5f, 76.0f, vh), vh * 0.5f,
                        Color.FromArgb(62, 255, 255, 255));
                    if (level > 0.0f)
                        r.FillRoundedRect(new RectangleF(vx + 24.0f, top + 149.0f - vh * 0.5f, Math.Max(vh, 76.0f * level), vh), vh * 0.5f, sliderCol);
                    r.AddHitRegion("m-vol", volTrack, null, normX => WindowsSystemHooks.SetMasterVolume(state, normX * 100.0f, showPopup: false));
                    r.AddHitRegion("m-mute", muteBtn, () => WindowsSystemHooks.ToggleMasterOutputMute(state, showPopup: false));

                    // Loop track pill button (sized to measured text width so "Loop" never truncates at larger scales)
                    bool loopOn = state.MediaLoopEnabled;
                    string loopLabel = loopOn ? "\u21BB On" : "\u21BB Loop";
                    float loopW = MeasureButtonWidth(r, state, loopLabel, 10.0f, true, 18.0f, 56.0f, 108.0f);
                    var loopBtn = new RectangleF(volTrack.Right + 10.0f, top + 138.0f, loopW, 22.0f);
                    float loopHov = EaseHover(state, "m-loop", r.IsHovered(loopBtn, state.PointerDipX, state.PointerDipY));
                    r.FillRoundedRect(loopBtn, 11.0f, loopOn
                        ? musicInk
                        : Color.FromArgb((int)(28 + 24 * loopHov), musicInk.R, musicInk.G, musicInk.B));
                    Color loopTxtCol = loopOn ? ThemeSpec.AdaptiveInkForBackground(musicInk) : musicInk;
                    r.DrawTextStr(loopLabel, loopBtn, 10.0f, true, loopTxtCol, hAlign: StringAlignment.Center);
                    r.AddHitRegion("m-loop", loopBtn, () => state.MediaLoopEnabled = !state.MediaLoopEnabled);

                    // Palette button (album gradient toggle) positioned in the bottom control row, clear of the tab bar
                    bool albumBg = s.CardBackground == CardBackgroundMode.AlbumColours;
                    float palX = loopBtn.Right + 8.0f;
                    var palBtn = new RectangleF(palX, top + 137.0f, 24.0f, 24.0f);
                    float palHov = EaseHover(state, "m-pal", r.IsHovered(palBtn, state.PointerDipX, state.PointerDipY));
                    if (albumBg)
                    {
                        r.FillRoundedRect(palBtn, 8.0f, Color.FromArgb((int)((0.16f + 0.1f * palHov) * 255), 255, 255, 255));
                    }
                    else
                    {
                        if (palHov > 0.003f)
                            r.FillRoundedRect(palBtn, 8.0f, Color.FromArgb((int)(0.14f * palHov * 255), 255, 255, 255));
                        using var palPen = new Pen(Color.FromArgb((int)(0.18f * 255), musicInk.R, musicInk.G, musicInk.B), 1.0f);
                        r.G.DrawPath(palPen, RoundedRectPath(new RectangleF(palX + 0.5f, palBtn.Y + 0.5f, 23.0f, 23.0f), 7.5f));
                    }
                    r.DrawLucideIcon("palette", palX + 12.0f, palBtn.Y + 12.0f, 14.0f,
                        albumBg ? musicInk : Color.FromArgb(148, musicInk.R, musicInk.G, musicInk.B));
                    r.AddHitRegion("m-pal", palBtn, () =>
                    {
                        s.CardBackground = albumBg ? CardBackgroundMode.Plain : CardBackgroundMode.AlbumColours;
                        ConfigManager.SaveAtomic(state);
                    });

                    // Lyrics button + Fullscreen BetterLyrics button right next to it (hidden for local media files)
                    if (!isLocalMedia)
                    {
                        var lyrBtn = new RectangleF(palBtn.Right + 6.0f, top + 137.0f, 24.0f, 24.0f);
                        r.FillRoundedRect(lyrBtn, 8.0f, state.ShowLyricsInIsland ? sliderCol : Color.FromArgb(28, musicInk.R, musicInk.G, musicInk.B));
                        r.DrawLucideIcon("message-circle", lyrBtn.X + 12.0f, lyrBtn.Y + 12.0f, 13.0f,
                            state.ShowLyricsInIsland ? ThemeSpec.AdaptiveInkForBackground(sliderCol) : musicInk);
                        r.AddHitRegion("music-lyrics", lyrBtn, () =>
                        {
                            state.ShowLyricsInIsland = !state.ShowLyricsInIsland;
                            WindowsSystemHooks.RequestUiWake();
                        });

                        // Built-in Fullscreen BetterLyrics button right next to Lyrics
                        var fsBtn = new RectangleF(lyrBtn.Right + 6.0f, top + 137.0f, 24.0f, 24.0f);
                        bool fsOpen = FullscreenLyricsForm.IsOpen;
                        r.FillRoundedRect(fsBtn, 8.0f, fsOpen ? sliderCol : Color.FromArgb(28, musicInk.R, musicInk.G, musicInk.B));
                        r.DrawLucideIcon("maximize", fsBtn.X + 12.0f, fsBtn.Y + 12.0f, 12.5f,
                            fsOpen ? ThemeSpec.AdaptiveInkForBackground(sliderCol) : musicInk);
                        r.AddHitRegion("music-lyrics-fs", fsBtn, () => FullscreenLyricsForm.Toggle(state));
                    }

                    // Subtle live clock tucked cleanly in the top-right corner of the Music card (clear of all controls)
                    string nowClockStr = s.Use24HourClock
                        ? DateTime.Now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                        : DateTime.Now.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
                    r.DrawTextStr(nowClockStr, new RectangleF(left + width - 82.0f, top + 34.0f, 64.0f, 16.0f),
                        9.6f, true, Color.FromArgb(148, musicInk.R, musicInk.G, musicInk.B), mono: true, hAlign: StringAlignment.Far);

                    if (state.ShowLyricsInIsland)
                    {
                        // Seamless, box-free lyrics directly on the unified Music card gradient
                        // with smooth top & bottom opacity fade so lines appear/dissolve out of nowhere.
                        float lyrY = top + 164.0f;
                        float lyrH = 136.0f;
                        var lyrBox = new RectangleF(bodyLeft - 4.0f, lyrY, bodyW + 8.0f, lyrH);

                        Region oldClip = r.G.Clip;
                        r.G.SetClip(lyrBox, CombineMode.Intersect);

                        if (!state.Media.HasSession || state.Media.Lyrics.Count == 0)
                        {
                            string msg = state.Media.LyricsFetching ? "Searching synced lyrics…" : "No synced lyrics available";
                            r.DrawTextStr(msg, lyrBox, 12.5f, true, Color.FromArgb(205, 245, 245, 248), hAlign: StringAlignment.Center);
                            if (state.Media.LyricsFetching)
                            {
                                float loadW = Math.Max(56.0f, bodyW * 0.28f);
                                float loadT = 0.5f + 0.5f * MathF.Sin(timeSec * 3.6f);
                                float loadX = bodyLeft + 18.0f + (bodyW - 36.0f - loadW) * loadT;
                                r.FillRoundedRect(new RectangleF(loadX, lyrY + lyrH - 18.0f, loadW, 3.0f), 1.5f, sliderCol);
                            }
                        }
                        else
                        {
                            int count = state.Media.Lyrics.Count;
                            int activeIdx = Math.Clamp(state.Media.ActiveLyricIndex, 0, count - 1);
                            float smoothIdx = Math.Clamp(state.LyricsSmoothIndex, 0.0f, Math.Max(0, count - 1));
                            float rowPitch = 34.0f;
                            float centerY = lyrY + lyrH * 0.50f;
                            float fadeBand = 38.0f; // smooth fade-in from bottom & fade-out at top

                            double curStart = state.Media.Lyrics[activeIdx].TimestampSec;
                            double nextStart = activeIdx + 1 < count ? state.Media.Lyrics[activeIdx + 1].TimestampSec : (curStart + 4.0);
                            double lineDur = Math.Max(0.4, nextStart - curStart);
                            float lineProg = Math.Clamp((float)((state.Media.PositionSec + 0.18 - curStart) / lineDur), 0.0f, 1.0f);

                            int fromI = Math.Max(0, activeIdx - 3);
                            int toI = Math.Min(count - 1, activeIdx + 3);
                            float savedOp = r.Opacity;
                            for (int i = fromI; i <= toI; ++i)
                            {
                                float rel = i - smoothIdx;
                                float lineCenterY = centerY + rel * rowPitch;
                                float distFromTop = lineCenterY - lyrY;
                                float distFromBot = (lyrY + lyrH) - lineCenterY;
                                float edgeDist = MathF.Min(distFromTop, distFromBot);
                                if (edgeDist <= 2.0f) continue;

                                float edgeFade = Math.Clamp(edgeDist / fadeBand, 0.0f, 1.0f);
                                // Smoothstep so lines materialize and dissolve gracefully
                                edgeFade = edgeFade * edgeFade * (3.0f - 2.0f * edgeFade);

                                float dist = MathF.Abs(rel);
                                bool isActive = (i == activeIdx);
                                float baseAlpha = isActive ? 1.0f : Math.Clamp(0.56f - dist * 0.14f, 0.14f, 0.56f);
                                float finalAlpha = baseAlpha * edgeFade;
                                if (finalAlpha <= 0.02f) continue;

                                float fontSize = isActive ? 15.2f : 11.6f;
                                string txt = state.Media.Lyrics[i].Text ?? "";
                                var lineRect = new RectangleF(bodyLeft + 6.0f, lineCenterY - 16.0f, bodyW - 12.0f, 32.0f);

                                if (isActive)
                                {
                                    // Base crisp semi-lit active line (no box!)
                                    r.Opacity = savedOp * finalAlpha * 0.50f;
                                    r.DrawTextStr(txt, lineRect, fontSize, true, Color.FromArgb(255, 255, 255, 255), hAlign: StringAlignment.Center);
                                    // Karaoke left-to-right bright white sweep clipped to lineProg
                                    Region preSweep = r.G.Clip;
                                    float sweepW = lineRect.Width * Math.Clamp(lineProg * 1.06f, 0.05f, 1.0f);
                                    r.G.SetClip(new RectangleF(lineRect.X, lineRect.Y, sweepW, lineRect.Height), CombineMode.Intersect);
                                    r.Opacity = savedOp * finalAlpha;
                                    r.DrawTextStr(txt, lineRect, fontSize, true, Color.FromArgb(255, 255, 255, 255), hAlign: StringAlignment.Center);
                                    r.G.Clip = preSweep;
                                }
                                else
                                {
                                    r.Opacity = savedOp * finalAlpha;
                                    r.DrawTextStr(txt, lineRect, fontSize, false, Color.FromArgb(255, 236, 238, 244), hAlign: StringAlignment.Center);
                                }

                                double seekTs = state.Media.Lyrics[i].TimestampSec;
                                if (seekTs >= 0.0)
                                {
                                    r.AddHitRegion($"lyr-seek-{i}", lineRect, () => WindowsSystemHooks.SeekMediaPosition(state, seekTs));
                                }
                            }
                            r.Opacity = savedOp;
                        }
                        r.G.Clip = oldClip;
                    }
                    break;
                }

                case PanelId.Web:
                {
                    if (state.ShowDeckInIsland)
                    {
                        r.DrawTextStr("PC Deck \u00B7 Local Encrypted Wi-Fi Remote", new RectangleF(bodyLeft, bodyTop, 260, 20), 12.0f, true, theme.TextPrimary);
                        var backWeb = new RectangleF(bodyLeft + bodyW - 64, bodyTop, 64, 20);
                        r.FillRoundedRect(backWeb, 8, Color.FromArgb(24, 255, 255, 255));
                        r.DrawTextStr("Web", backWeb, 10.5f, true, theme.TextMuted, hAlign: StringAlignment.Center);
                        r.AddHitRegion("deck-to-web", backWeb, () => state.ShowDeckInIsland = false);

                        if (!s.PcDeckEnabled)
                        {
                            var box = new RectangleF(bodyLeft, bodyTop + 28, bodyW, 110);
                            r.FillRoundedRect(box, 12 * s.CornerRadiusScale, Color.FromArgb(18, 255, 255, 255));
                            r.DrawTextStr(state.IsNetworkPrivate
                                ? "PC Deck is off.\nTurn on to pair your Android phone over Private Wi-Fi."
                                : "Windows network is Public.\nSwitch to Private Wi-Fi to enable PC Deck.",
                                new RectangleF(bodyLeft + 14, bodyTop + 36, bodyW - 28, 46), 11.0f, false, theme.TextMuted, hAlign: StringAlignment.Center, noWrap: false);
                            var turnOnBtn = new RectangleF(bodyLeft + 110, bodyTop + 92, bodyW - 220, 32);
                            r.FillRoundedRect(turnOnBtn, 16, theme.Accent);
                            r.DrawTextStr("Turn on", turnOnBtn, 12.0f, true, ThemeSpec.AdaptiveInkForBackground(theme.Accent), hAlign: StringAlignment.Center);
                            r.AddHitRegion("deck-turn-on", turnOnBtn, () =>
                            {
                                if (LocalNetworkServers.DetectPrivateNetworkAndLocalIp(state))
                                {
                                    s.PcDeckEnabled = true;
                                    LocalNetworkServers.GenerateTwoMinutePairingCode(state);
                                    LocalNetworkServers.ApplyDeckEnabled(state);
                                    ConfigManager.SaveAtomic(state);
                                }
                            });
                        }
                        else
                        {
                            string qrPayload = LocalNetworkServers.BuildDeckPairingQrPayload(state);
                            r.DrawQrCode(qrPayload, bodyLeft + 4, bodyTop + 28, 98, Color.FromArgb(255, 12, 12, 14), Color.FromArgb(255, 239, 237, 232));
                            r.DrawTextStr($"Code: {state.ActivePairingCode} (2 min)", new RectangleF(bodyLeft + 114, bodyTop + 28, bodyW - 114, 20), 12.5f, true, theme.Accent, mono: true);
                            r.DrawTextStr($"Paired phones: {state.PairedDeckDevices.Count} \u00B7 {state.LocalPrivateIp}:{s.PcDeckTlsPort}", new RectangleF(bodyLeft + 114, bodyTop + 50, bodyW - 114, 18), 10.5f, false, theme.TextMuted);
                            if (state.PairedDeckDevices.Count > 0)
                            {
                                var dev = state.PairedDeckDevices[0];
                                r.DrawTextStr($"{dev.Model} ({dev.OsVersion}) \u00B7 {dev.KeyFingerprint}", new RectangleF(bodyLeft + 114, bodyTop + 70, bodyW - 114, 16), 9.5f, false, theme.TextFaint, mono: true);
                            }
                            var addBtn = new RectangleF(bodyLeft + 114, bodyTop + 94, 96, 28);
                            r.FillRoundedRect(addBtn, 10, Color.FromArgb(26, 255, 255, 255));
                            r.DrawTextStr("Add phone", addBtn, 10.5f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                            r.AddHitRegion("deck-add-phone", addBtn, () => LocalNetworkServers.GenerateTwoMinutePairingCode(state));

                            var offBtn = new RectangleF(bodyLeft + 218, bodyTop + 94, 80, 28);
                            r.FillRoundedRect(offBtn, 10, Color.FromArgb(52, 255, 69, 58));
                            r.DrawTextStr("Turn off", offBtn, 10.5f, true, Color.FromArgb(255, 255, 105, 97), hAlign: StringAlignment.Center);
                            r.AddHitRegion("deck-turn-off", offBtn, () => { s.PcDeckEnabled = false; LocalNetworkServers.ApplyDeckEnabled(state); ConfigManager.SaveAtomic(state); });
                        }
                        break;
                    }

                    // 3-column × 2-row Web Drawer site grid matching the reference layout (step_65_shot_1.png):
                    // brand-tinted horizontal gradient cards, left icon badge, title + domain,
                    // hover 'x' remove icon, and dashed "+ Add a site" slot in the next cell.
                    int siteCount = Math.Min(5, state.PinnedSites.Count);
                    for (int i = 0; i < siteCount; ++i)
                    {
                        int col = i % 3;
                        int row = i / 3;
                        float tx = left + 16.0f + col * 126.0f;
                        float ty = top + 28.0f + row * 54.0f;
                        var tile = new RectangleF(tx, ty, 118.0f, 46.0f);
                        var site = state.PinnedSites[i];
                        Color brand = FaviconCache.TryGetBrandColor(site.Url, site.BadgeColor);
                        bool hovered = r.IsHovered(tile, state.PointerDipX, state.PointerDipY);
                        float tHov = EaseHover(state, $"web-card-{i}", hovered);
                        using (var cardPath = RoundedRectPath(tile, 13.0f))
                        using (var cardGrad = new LinearGradientBrush(tile,
                            Color.FromArgb((int)(92 + 26 * tHov), brand.R, brand.G, brand.B),
                            Color.FromArgb(238, 22, 22, 24), 0.0f))
                        {
                            r.G.FillPath(cardGrad, cardPath);
                            using var borderPen = new Pen(Color.FromArgb((int)(22 + 28 * tHov), 255, 255, 255), 1.0f);
                            r.G.DrawPath(borderPen, cardPath);
                        }
                        var badgeBox = new RectangleF(tx + 9.0f, ty + 9.0f, 28.0f, 28.0f);
                        Bitmap? favIcon = FaviconCache.TryGetOrFetch(site.Url);
                        if (favIcon != null)
                        {
                            var favRect = new RectangleF(badgeBox.X + 2.0f, badgeBox.Y + 2.0f, 24.0f, 24.0f);
                            using var favClip = RoundedRectPath(favRect, 6.0f);
                            var prevClip = r.G.Clip;
                            var prevInterp = r.G.InterpolationMode;
                            r.G.SetClip(favClip, CombineMode.Intersect);
                            r.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            r.G.DrawImage(favIcon, favRect);
                            r.G.InterpolationMode = prevInterp;
                            r.G.Clip = prevClip;
                        }
                        else
                        {
                            r.FillCircle(badgeBox.X + 14.0f, badgeBox.Y + 14.0f, 11.5f, brand);
                            string glyph = string.IsNullOrEmpty(site.Title) ? "W" : site.Title.Substring(0, 1).ToUpperInvariant();
                            r.DrawTextStr(glyph, badgeBox, 10.5f, true, Color.White, hAlign: StringAlignment.Center);
                        }

                        r.DrawTextStr(site.Title,
                            new RectangleF(tx + 43.0f, ty + 6.0f, 64.0f, 17.0f), 11.5f, true, theme.TextPrimary);
                        // The tile is narrow: show the domain, which fits its line, instead of
                        // an address that was cut to a single letter.
                        string shortUrl = site.Url.Replace("https://", "").Replace("http://", "").TrimEnd('/');
                        int slash = shortUrl.IndexOf('/');
                        if (slash > 0) shortUrl = shortUrl.Substring(0, slash);
                        if (shortUrl.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) shortUrl = shortUrl.Substring(4);
                        // A subdomain is what made the line 119 px wide in a 68 px box.
                        string[] parts = shortUrl.Split('.');
                        if (parts.Length > 2) shortUrl = parts[^2] + "." + parts[^1];
                        r.DrawTextStr(shortUrl,
                            new RectangleF(tx + 43.0f, ty + 23.0f, 68.0f, 14.0f), 9.5f, false, theme.TextMuted);

                        int capIdx = i;
                        if (hovered && state.PinnedSites.Count > 1)
                        {
                            var delRect = new RectangleF(tile.Right - 18.0f, tile.Top + 4.0f, 14.0f, 14.0f);
                            r.DrawTextStr("\u00D7", delRect, 10.0f, true, Color.FromArgb(200, 230, 232, 236), hAlign: StringAlignment.Center);
                            r.AddHitRegion($"web-del-{i}", delRect, () =>
                            {
                                if (capIdx >= 0 && capIdx < state.PinnedSites.Count)
                                    state.PinnedSites.RemoveAt(capIdx);
                            });
                        }

                        r.AddHitRegion($"web-{i}", tile, () =>
                        {
                            if (capIdx >= 0 && capIdx < state.PinnedSites.Count)
                            {
                                state.CurrentWebDrawerTitle = state.PinnedSites[capIdx].Title;
                                state.CurrentWebDrawerUrl = state.PinnedSites[capIdx].Url;
                                state.WebDrawerVisible = true;
                                AuxiliaryWindows.UpdateDrawers(state);
                            }
                        });
                    }

                    // Dashed "+ Add a site" tile placed cleanly in the next grid cell
                    int addCol = siteCount % 3;
                    int addRow = siteCount / 3;
                    var addTile = new RectangleF(left + 16.0f + addCol * 126.0f, top + 28.0f + addRow * 54.0f, 118.0f, 46.0f);
                    using (var dash = new Pen(theme.Edge, 1.3f))
                    {
                        dash.DashStyle = DashStyle.Custom;
                        dash.DashPattern = new[] { 4.0f, 4.0f };
                        r.G.DrawPath(dash, RoundedRectPath(addTile, 13.0f));
                    }
                    r.DrawLucideIcon("plus", addTile.X + 22.0f, addTile.Y + 23.0f, 12.5f, theme.TextMuted);
                    r.DrawTextStr("Add a site", new RectangleF(addTile.X + 34.0f, addTile.Y + 11.0f, 78.0f, 24.0f), 11.5f, false, theme.TextPrimary);
                    r.AddHitRegion("web-add", addTile, () => FeatureActions.PromptAddSite(state));

                    // Footer row: hint on left, PC Deck pill anchored safely on the right so it is
                    // NEVER covered when more sites are added to the grid above.
                    float hintW = s.PcDeckEnabled ? Math.Max(140.0f, width - 130.0f) : Math.Max(200.0f, width - 32.0f);
                    r.DrawTextStr("Add a site: any page, signed in, one click away.",
                        new RectangleF(left + 16.0f, top + 202.0f, hintW, 18.0f), 11.2f, false, theme.TextMuted);

                    // PC Deck stays reachable from here, but only once the user turns it on.
                    if (s.PcDeckEnabled)
                    {
                        var deckBtn = new RectangleF(left + width - 102.0f, top + 196.0f, 86.0f, 28.0f);
                        float dkHov = EaseHover(state, "web-to-deck", r.IsHovered(deckBtn, state.PointerDipX, state.PointerDipY));
                        r.FillRoundedRect(deckBtn, 14.0f, Color.FromArgb((int)(28 + 26 * dkHov), 255, 255, 255));
                        r.DrawRoundedRect(deckBtn, 14.0f, Color.FromArgb((int)(46 + 44 * dkHov), 255, 255, 255), 1.0f);
                        r.DrawTextStr("PC Deck", deckBtn, 11.5f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.AddHitRegion("web-to-deck", deckBtn, () => state.ShowDeckInIsland = true);
                    }
                    break;
                }

                case PanelId.Notifications:
                {
                    int total = state.Notifications.Count;
                    int maxVisible = Math.Clamp((int)((height - 78.0f) / 68.0f), 1, 6);
                    int shown = Math.Min(maxVisible, total);
                    int maxScrollOff = Math.Max(0, total - shown);
                    state.NotificationScrollOffset = Math.Clamp(state.NotificationScrollOffset, 0, maxScrollOff);
                    if (shown == 0)
                    {
                        r.DrawLucideIcon("bell", left + width * 0.5f, top + height * 0.42f, 26.0f, theme.TextFaint, 1.5f);
                        r.DrawTextStr("No notifications yet",
                            new RectangleF(left + 16.0f, top + height * 0.42f + 22.0f, width - 32.0f, 24.0f), 13.5f, false, theme.TextMuted, hAlign: StringAlignment.Center);
                    }
                    else
                    {
                        float rowH = 60.0f;
                        float rowGap = 8.0f;
                        bool hasScrollbar = total > shown;
                        float listW = width - 32.0f - (hasScrollbar ? 12.0f : 0.0f);
                        for (int i = 0; i < shown; ++i)
                        {
                            int nIdx = state.NotificationScrollOffset + i;
                            if (nIdx < 0 || nIdx >= total) break;
                            float ry = top + 34.0f + i * (rowH + rowGap);
                            var baseRow = new RectangleF(left + 16.0f, ry, listW, rowH);
                            var n = state.Notifications[nIdx];
                            float nHov = EaseHover(state, $"notif-{i}", r.IsHovered(baseRow, state.PointerDipX, state.PointerDipY));
                            var row = new RectangleF(baseRow.X, baseRow.Y - 1.5f * nHov, baseRow.Width, baseRow.Height);
                            Color cardFill = theme.IsLight
                                ? Color.FromArgb((int)(22 + 18 * nHov), 12, 12, 14)
                                : Color.FromArgb((int)(26 + 24 * nHov), 255, 255, 255);
                            r.FillRoundedRect(row, 15.0f, cardFill);
                            if (nHov > 0.04f)
                            {
                                r.DrawRoundedRect(row, 15.0f, Color.FromArgb((int)(56 * nHov), theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.0f);
                            }

                            // Real sender application icon (phone notifications without an app icon use smartphone icon!)
                            var iconRect = new RectangleF(row.X + 11.0f, row.Y + (row.Height - 40.0f) * 0.5f, 40.0f, 40.0f);
                            bool isNotchAi = IsNotchAiName(n.AppName);
                            bool showStatusOutline = !isNotchAi && IsAgentStatusColor(n.AccentColor);
                            Bitmap appIcon = isNotchAi ? null : AppIcons.ForAppName(n.AppName, n.ProcessId);
                            bool isPhoneNotif = n.ProcessId == 0 && (
                                (n.AppName ?? "").IndexOf("phone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                (n.AppName ?? "").IndexOf("ios", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                (n.AppName ?? "").IndexOf("android", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                (n.AppName ?? "").IndexOf("sms", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                (n.AppName ?? "").IndexOf("deck", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                (n.Title ?? "").IndexOf("sms", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                (n.Title ?? "").IndexOf("iphone", StringComparison.OrdinalIgnoreCase) >= 0);
                            if (appIcon != null)
                            {
                                r.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                float pad = showStatusOutline ? 2.5f : 1.0f;
                                try { r.G.DrawImage(appIcon, iconRect.X + pad, iconRect.Y + pad, iconRect.Width - pad * 2.0f, iconRect.Height - pad * 2.0f); } catch { }
                                if (showStatusOutline)
                                {
                                    r.DrawRoundedRect(iconRect, 11.0f, Color.FromArgb(215, n.AccentColor.R, n.AccentColor.G, n.AccentColor.B), 1.5f);
                                }
                            }
                            else if (TryDrawAgentBadge(r, n.AppName, showStatusOutline ? RectangleF.Inflate(iconRect, -1.5f, -1.5f) : iconRect))
                            {
                                if (showStatusOutline)
                                {
                                    r.DrawRoundedRect(iconRect, 11.0f, Color.FromArgb(215, n.AccentColor.R, n.AccentColor.G, n.AccentColor.B), 1.5f);
                                }
                            }
                            else
                            {
                                r.DrawLucideIcon(isPhoneNotif ? "smartphone" : "bell", iconRect.X + iconRect.Width * 0.5f, iconRect.Y + iconRect.Height * 0.5f, 20.0f, n.AccentColor, 1.7f);
                                if (showStatusOutline)
                                {
                                    r.DrawRoundedRect(iconRect, 11.0f, Color.FromArgb(215, n.AccentColor.R, n.AccentColor.G, n.AccentColor.B), 1.5f);
                                }
                            }

                            string sender = string.IsNullOrWhiteSpace(n.AppName) ? n.Title : n.AppName;
                            string titleLine = (!string.IsNullOrWhiteSpace(n.AppName) && !string.IsNullOrWhiteSpace(n.Title) &&
                                !string.Equals(n.AppName, n.Title, StringComparison.OrdinalIgnoreCase))
                                ? $"{sender} \u00B7 {n.Title}"
                                : sender;
                            string summary = string.IsNullOrWhiteSpace(n.Body) ? n.Title : n.Body;
                            r.DrawTextStr(titleLine, new RectangleF(iconRect.Right + 12.0f, row.Y + 9.0f, row.Width - 122.0f, 22.0f), 13.5f, true, theme.TextPrimary);
                            r.DrawTextStr(summary, new RectangleF(iconRect.Right + 12.0f, row.Y + 32.0f, row.Width - 122.0f, 21.0f), 11.8f, false, theme.TextMuted);

                            string ts = s.ClockTimestampsInNotifications && !string.IsNullOrEmpty(n.TimeStr)
                                ? n.TimeStr
                                : (string.IsNullOrEmpty(n.RelativeStr) ? "now" : n.RelativeStr);
                            r.DrawTextStr(ts, new RectangleF(row.Right - 64.0f, row.Y + 10.0f, 52.0f, 18.0f), 11.0f, false, theme.TextMuted, hAlign: StringAlignment.Far);

                            // Count extra notices from same sender as "+N" badge
                            int sameSender = 0;
                            foreach (var other in state.Notifications)
                                if (string.Equals(other.AppName, n.AppName, StringComparison.OrdinalIgnoreCase)) sameSender++;
                            if (sameSender > 1)
                            {
                                r.DrawTextStr($"+{sameSender - 1}", new RectangleF(row.Right - 50.0f, row.Y + 32.0f, 38.0f, 18.0f), 11.2f, true, theme.Accent, hAlign: StringAlignment.Far);
                            }

                            NotificationItem capturedNotif = n;
                            r.AddHitRegion($"notif-open-{i}", baseRow, () =>
                            {
                                WindowsSystemHooks.OpenNotificationTarget(capturedNotif);
                                state.IslandOpen = false;
                                state.OpenSpring.SetTarget(0.0f, state.Settings.ReduceMotion);
                                state.FadeSpring.SetTarget(0.0f, state.Settings.ReduceMotion);
                                state.NotchSpring.SetTarget(100.0f, state.Settings.ReduceMotion);
                            });
                        }

                        // Sleek interactive side scrollbar track when more notifications exist than fit
                        if (hasScrollbar)
                        {
                            float trackX = left + width - 15.0f;
                            float trackY = top + 36.0f;
                            float trackH = Math.Max(48.0f, shown * (rowH + rowGap) - rowGap - 4.0f);
                            var trackR = new RectangleF(trackX, trackY, 5.0f, trackH);
                            r.FillRoundedRect(trackR, 2.5f, Color.FromArgb(32, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                            float thumbH = Math.Max(26.0f, trackH * ((float)shown / total));
                            float frac = maxScrollOff > 0 ? Math.Clamp((float)state.NotificationScrollOffset / maxScrollOff, 0.0f, 1.0f) : 0.0f;
                            float thumbY = trackY + (trackH - thumbH) * frac;
                            r.FillRoundedRect(new RectangleF(trackX, thumbY, 5.0f, thumbH), 2.5f, Color.FromArgb(185, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                            var scrollHit = new RectangleF(trackX - 12.0f, trackY - 4.0f, 26.0f, trackH + 8.0f);
                            r.AddHitRegion("notif-scroll", scrollHit, null, normY =>
                            {
                                // Account for thumb half-height so dragging tracks the exact center of the thumb without jumping
                                float topDown = Math.Clamp(1.0f - normY, 0.0f, 1.0f);
                                float padFrac = thumbH * 0.5f / Math.Max(1.0f, trackH);
                                float usable = Math.Clamp((topDown - padFrac) / Math.Max(0.05f, 1.0f - padFrac * 2.0f), 0.0f, 1.0f);
                                int nextOff = Math.Clamp((int)MathF.Round(usable * maxScrollOff), 0, maxScrollOff);
                                if (nextOff != state.NotificationScrollOffset)
                                {
                                    state.NotificationScrollOffset = nextOff;
                                    WindowsSystemHooks.RequestUiWake();
                                }
                            }, verticalDrag: true);
                        }

                        // Centered footer with clean padding & hoverable "Clear all" pill (never clipped!)
                        string countLabel = total == 1 ? "1 notification" : $"{total} notifications";
                        float footY = top + height - 30.0f;
                        r.DrawTextStr(countLabel, new RectangleF(left + width * 0.5f - 122.0f, footY, 114.0f, 22.0f), 11.4f, false, theme.TextMuted, hAlign: StringAlignment.Far);
                        var clearRect = new RectangleF(left + width * 0.5f + 4.0f, footY - 2.0f, 76.0f, 24.0f);
                        float clrHov = EaseHover(state, "notif-clear", r.IsHovered(clearRect, state.PointerDipX, state.PointerDipY));
                        r.FillRoundedRect(clearRect, 12.0f, Color.FromArgb((int)(20 + 24 * clrHov), 255, 255, 255));
                        r.DrawTextStr("Clear all", clearRect, 11.2f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.AddHitRegion("notif-clear", clearRect, () =>
                        {
                            state.Notifications.Clear();
                            state.NotificationScrollOffset = 0;
                            foreach (var ag in state.Agents)
                            {
                                ag.NeedsInput = false;
                                ag.IsAlmostDone = false;
                            }
                            state.Agents.RemoveAll(a => IsNotchAiName(a.AgentType));
                            WindowsSystemHooks.RequestUiWake();
                        });
                    }
                    break;
                }

                case PanelId.Chat:
                {
                    // Horizontally centered status box filling bodyW cleanly + properly padded Start/Stop pill
                    var box = new RectangleF(bodyLeft, bodyTop + 2.0f, bodyW, 74.0f);
                    r.FillRoundedRect(box, 16.0f, Color.FromArgb(22, 255, 255, 255));
                    string chatLabel = s.StreamChatEnabled ? "Chat overlay is live." : "Chat overlay is stopped.";
                    float boxMidY = box.Y + box.Height * 0.5f;
                    float labelEstW = chatLabel.Length * 7.8f;
                    float groupW = 16.0f + 10.0f + labelEstW;
                    float groupX = box.X + Math.Max(14.0f, (box.Width - groupW) * 0.5f);
                    Color ringCol = s.StreamChatEnabled ? Color.FromArgb(255, 48, 209, 88) : Color.FromArgb(155, 255, 255, 255);
                    if (s.StreamChatEnabled)
                        r.FillCircle(groupX + 8.0f, boxMidY, 4.5f, ringCol);
                    using (var ring = new Pen(ringCol, 2.0f))
                        r.G.DrawEllipse(ring, groupX, boxMidY - 8.0f, 16.0f, 16.0f);
                    r.DrawTextStr(chatLabel,
                        new RectangleF(groupX + 26.0f, boxMidY - 12.0f, Math.Max(120.0f, box.Right - (groupX + 34.0f)), 24.0f), 14.0f, false, theme.TextPrimary);

                    string chatBtnLabel = s.StreamChatEnabled ? "Stop" : "Start";
                    var startBtn = new RectangleF(bodyLeft, box.Bottom + 12.0f, 86.0f, 32.0f);
                    float stHov = EaseHover(state, "chat-start", r.IsHovered(startBtn, state.PointerDipX, state.PointerDipY));
                    r.FillRoundedRect(startBtn, 16.0f, Color.FromArgb(255, (int)(239 + 16 * stHov), (int)(237 + 18 * stHov), (int)(232 + 22 * stHov)));
                    using (var playBrush = new SolidBrush(Color.FromArgb(255, 12, 12, 14)))
                    {
                        if (s.StreamChatEnabled)
                        {
                            r.G.FillRectangle(playBrush, startBtn.X + 16.0f, startBtn.Y + 11.0f, 10.0f, 10.0f);
                        }
                        else
                        {
                            r.G.FillPolygon(playBrush, new[]
                            {
                                new PointF(startBtn.X + 17.0f, startBtn.Y + 10.0f),
                                new PointF(startBtn.X + 27.0f, startBtn.Y + 16.0f),
                                new PointF(startBtn.X + 17.0f, startBtn.Y + 22.0f)
                            });
                        }
                    }
                    r.DrawTextStr(chatBtnLabel,
                        new RectangleF(startBtn.X + 31.0f, startBtn.Y, startBtn.Width - 38.0f, startBtn.Height), 12.6f, true, Color.FromArgb(255, 12, 12, 14));
                    r.AddHitRegion("chat-toggle", startBtn, () =>
                    {
                        s.StreamChatEnabled = !s.StreamChatEnabled;
                        state.ChatDrawerVisible = s.StreamChatEnabled;
                        AuxiliaryWindows.UpdateDrawers(state);
                        ConfigManager.SaveAtomic(state);
                    });
                    break;
                }

                case PanelId.Shelf:
                {
                    // Header: "Shelf · N files", "Copy", white pill "Send to phone", and "Clear"
                    float ts = Math.Clamp(s.TextScale * Math.Max(1.0f, r.TextScaleMultiplier), 1.0f, 1.85f);
                    var clrBtn = new RectangleF(bodyLeft + bodyW - 26.0f, bodyTop - 2.0f, 26.0f, 26.0f);
                    float phoneTextW = Math.Clamp(86.0f * ts, 88.0f, 136.0f);
                    float phoneBtnW = phoneTextW + 28.0f;
                    var phoneBtn = new RectangleF(clrBtn.X - 8.0f - phoneBtnW, bodyTop - 2.0f, phoneBtnW, 26.0f);
                    float copyBtnW = Math.Clamp(56.0f * ts, 60.0f, 92.0f);
                    var copyBtn = new RectangleF(phoneBtn.X - 8.0f - copyBtnW, bodyTop - 2.0f, copyBtnW, 26.0f);

                    float rightButtonsLeft = state.ShelfFiles.Count > 0 ? copyBtn.X - 6.0f : phoneBtn.X - 6.0f;
                    float shelfTitleW = Math.Clamp(58.0f * ts, 68.0f, Math.Max(68.0f, rightButtonsLeft - bodyLeft));
                    r.DrawTextStr("Shelf", new RectangleF(bodyLeft, bodyTop - 1.0f, shelfTitleW, 24.0f), 15.0f, true, theme.TextPrimary);
                    if (state.ShelfFiles.Count > 0)
                    {
                        float countW = Math.Max(0.0f, rightButtonsLeft - (bodyLeft + shelfTitleW + 2.0f));
                        if (countW >= 36.0f)
                        {
                            string countText = state.ShelfFiles.Count == 1 ? "\u00B7 1 file" : $"\u00B7 {state.ShelfFiles.Count} files";
                            r.DrawTextStr(countText, new RectangleF(bodyLeft + shelfTitleW + 2.0f, bodyTop + 1.0f, countW, 21.0f), 12.2f, false, theme.TextMuted);
                        }

                        float cpHov = EaseHover(state, "shelf-copy", r.IsHovered(copyBtn, state.PointerDipX, state.PointerDipY));
                        r.FillRoundedRect(copyBtn, 13.0f, Color.FromArgb((int)(24 + 22 * cpHov), 255, 255, 255));
                        r.DrawTextStr("Copy", copyBtn, 11.4f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.AddHitRegion("shelf-copy", copyBtn, () =>
                        {
                            if (WindowsSystemHooks.CopyShelfSelectionToClipboard(state))
                            {
                                state.ToastPopupType = TopPopupType.Notice;
                                state.ToastTitle = "Copied shelf files";
                                state.ToastSubtitle = "Ready to paste (Ctrl+V)";
                                state.ToastAccent = Color.FromArgb(255, 48, 209, 88);
                                state.ToastIsReminder = false;
                                state.ToastActive = true;
                                state.ToastExpireMs = ConfigManager.GetTickMs() + 2400;
                            }
                        });
                    }

                    r.FillRoundedRect(phoneBtn, 13.0f, Color.FromArgb(255, 242, 242, 245));
                    r.DrawLucideIcon("smartphone", phoneBtn.X + 15.0f, phoneBtn.Y + 13.0f, 13.0f, Color.FromArgb(255, 16, 16, 18));
                    r.DrawTextStr("Send to phone", new RectangleF(phoneBtn.X + 26.0f, phoneBtn.Y, phoneTextW, 26.0f), 11.4f, true, Color.FromArgb(255, 16, 16, 18));
                    r.AddHitRegion("shelf-phone", phoneBtn, () =>
                    {
                        state.SendToPhoneUrl = $"http://{state.LocalPrivateIp}:{s.PcDeckPort}/shelf";
                        state.SendToPhoneQrActive = true;
                        PhoneTransferQrWindow.ShowFor(state);
                    });

                    if (state.ShelfFiles.Count > 0)
                    {
                        float trHov = EaseHover(state, "shelf-clr", r.IsHovered(clrBtn, state.PointerDipX, state.PointerDipY));
                        if (trHov > 0.02f) r.FillRoundedRect(clrBtn, 13.0f, Color.FromArgb((int)(28 * trHov), 255, 255, 255));
                        r.DrawLucideIcon("trash", clrBtn.X + 13.0f, clrBtn.Y + 13.0f, 14.5f, theme.TextMuted);
                        r.AddHitRegion("shelf-clr", clrBtn, () =>
                        {
                            lock (state.SyncRoot) state.ShelfFiles.Clear();
                        });
                    }

                    if (state.ShelfFiles.Count == 0)
                    {
                        float dzAvailH = Math.Max(92.0f, (top + height - 14.0f) - (bodyTop + 34.0f));
                        var dropZone = new RectangleF(bodyLeft, bodyTop + 34.0f, bodyW, dzAvailH);
                        float dzHov = EaseHover(state, "shelf-dz", r.IsHovered(dropZone, state.PointerDipX, state.PointerDipY));
                        r.FillRoundedRect(dropZone, 16.0f, Color.FromArgb((int)(14 + 14 * dzHov), 255, 255, 255));
                        using (var dashPen = new Pen(Color.FromArgb((int)(88 + 40 * dzHov), theme.TextMuted.R, theme.TextMuted.G, theme.TextMuted.B), 1.4f) { DashStyle = DashStyle.Dash })
                        using (var dp = RoundedRectPath(dropZone, 16.0f))
                        {
                            r.G.DrawPath(dashPen, dp);
                        }
                        float midX = dropZone.X + dropZone.Width * 0.5f;
                        float midY = dropZone.Y + dropZone.Height * 0.46f;
                        // Layered 3-card fan illustration (subtle tilted file cards)
                        var prevT = r.G.Transform;
                        r.G.TranslateTransform(midX - 18.0f, midY - 18.0f);
                        r.G.RotateTransform(-12.0f - 4.0f * dzHov);
                        r.FillRoundedRect(new RectangleF(-11, -14, 22, 26), 4.5f, Color.FromArgb(55, 255, 255, 255));
                        r.DrawRoundedRect(new RectangleF(-11, -14, 22, 26), 4.5f, Color.FromArgb(80, 255, 255, 255), 1.0f);
                        r.G.Transform = prevT;

                        r.G.TranslateTransform(midX + 18.0f, midY - 18.0f);
                        r.G.RotateTransform(12.0f + 4.0f * dzHov);
                        r.FillRoundedRect(new RectangleF(-11, -14, 22, 26), 4.5f, Color.FromArgb(55, 255, 255, 255));
                        r.DrawRoundedRect(new RectangleF(-11, -14, 22, 26), 4.5f, Color.FromArgb(80, 255, 255, 255), 1.0f);
                        r.G.Transform = prevT;

                        var frontCard = new RectangleF(midX - 13.0f, midY - 33.0f - 2.0f * dzHov, 26.0f, 29.0f);
                        r.FillRoundedRect(frontCard, 5.5f, Color.FromArgb(95, 255, 255, 255));
                        r.DrawRoundedRect(frontCard, 5.5f, Color.FromArgb(145, 255, 255, 255), 1.0f);

                        float titleY = Math.Min(midY + 4.0f, dropZone.Bottom - 44.0f);
                        r.DrawTextStr("Drop files here", new RectangleF(dropZone.X + 16.0f, titleY, dropZone.Width - 32.0f, 22.0f), 13.0f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.DrawTextStr("They wait here until you need them", new RectangleF(dropZone.X + 16.0f, titleY + 21.0f, dropZone.Width - 32.0f, 20.0f), 11.0f, false, theme.TextMuted, hAlign: StringAlignment.Center);
                    }
                    else
                    {
                        if (_shelfPageOffset >= state.ShelfFiles.Count) _shelfPageOffset = 0;
                        int visCount = Math.Min(5, state.ShelfFiles.Count - _shelfPageOffset);
                        for (int i = 0; i < visCount; ++i)
                        {
                            int fileIdx = _shelfPageOffset + i;
                            var f = state.ShelfFiles[fileIdx];
                            RectangleF hitRect = GetShelfTileRect(bodyLeft, bodyTop, bodyW, i);
                            float fHov = EaseHover(state, $"shelf-f-{i}", r.IsHovered(hitRect, state.PointerDipX, state.PointerDipY));
                            float cx = hitRect.X + hitRect.Width * 0.5f;
                            var tile = new RectangleF(cx - 34.0f, hitRect.Y + 4.0f - 2.0f * fHov, 68.0f, 68.0f);
                            if (f.Selected || fHov > 0.02f)
                            {
                                r.FillRoundedRect(tile, 12.0f, Color.FromArgb(f.Selected ? 54 : (int)(26 * fHov), 255, 255, 255));
                            }
                            if (f.Selected)
                            {
                                r.DrawRoundedRect(tile, 12.0f, theme.Accent, 1.4f);
                            }

                            string ext = (f.Extension ?? "").TrimStart('.').ToUpperInvariant();
                            bool isImageFile = ext is "PNG" or "JPG" or "JPEG" or "WEBP" or "BMP" or "GIF";
                            Bitmap? realThumb = isImageFile ? LoadShelfImageThumb(f.FullPath) : null;
                            Bitmap? richArt = Art(ShelfTileArt(ext));
                            if (realThumb != null)
                            {
                                var prevTransform = r.G.Transform;
                                r.G.TranslateTransform(cx, tile.Y + tile.Height * 0.5f);
                                r.G.RotateTransform(-2.0f);
                                r.FillRoundedRect(new RectangleF(-28.0f, -29.0f, 56.0f, 58.0f), 5.0f, Color.FromArgb(255, 245, 243, 238));
                                r.G.DrawImage(realThumb, -24.5f, -25.5f, 49.0f, 42.0f);
                                r.G.Transform = prevTransform;
                            }
                            else if (richArt != null)
                            {
                                r.G.DrawImage(richArt, tile.X + 4.0f, tile.Y + 4.0f, tile.Width - 8.0f, tile.Height - 8.0f);
                            }
                            else
                            {
                                r.FillRoundedRect(tile, 12.0f, Color.FromArgb(20, 255, 255, 255));
                                DrawShelfThumb(r, tile, ext);
                            }

                            // Hover remove button in top-right of tile
                            if (fHov > 0.25f)
                            {
                                var rmRect = new RectangleF(tile.Right - 14.0f, tile.Y - 4.0f, 18.0f, 18.0f);
                                r.FillCircle(rmRect.X + 9.0f, rmRect.Y + 9.0f, 8.5f, Color.FromArgb(225, 28, 28, 32));
                                r.DrawLucideIcon("x", rmRect.X + 9.0f, rmRect.Y + 9.0f, 9.0f, theme.TextPrimary);
                                int rmIdx = fileIdx;
                                r.AddHitRegion($"shelf-rm-{i}", rmRect, () =>
                                {
                                    // The phone deck and the QR card change this list from
                                    // other threads; a remove must not race the paint.
                                    lock (state.SyncRoot)
                                    {
                                        if (rmIdx < state.ShelfFiles.Count) state.ShelfFiles.RemoveAt(rmIdx);
                                    }
                                });
                            }

                            r.DrawTextStr(MiddleEllipsis(f.DisplayName, 12), new RectangleF(hitRect.X, tile.Bottom + 4.0f, hitRect.Width, 20.0f), 11.4f, false,
                                Color.FromArgb(238, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), hAlign: StringAlignment.Center);
                            int idx = fileIdx;
                            r.AddHitRegion($"shelf-{i}", hitRect, () =>
                            {
                                lock (state.SyncRoot)
                                {
                                    if (idx < state.ShelfFiles.Count)
                                        state.ShelfFiles[idx].Selected = !state.ShelfFiles[idx].Selected;
                                }
                            });
                        }

                        r.DrawTextStr("Drag any file out to drop into apps, or click Copy / Ctrl+C",
                            new RectangleF(bodyLeft, top + height - 22.0f, bodyW, 18.0f), 10.6f, false, theme.TextFaint, hAlign: StringAlignment.Center);

                        if (state.ShelfFiles.Count > 5)
                        {
                            float chevX = bodyLeft + bodyW - 14.0f;
                            float chevY = bodyTop + 68.0f;
                            var chevRect = new RectangleF(chevX - 15.0f, chevY - 15.0f, 30.0f, 30.0f);
                            r.FillCircle(chevX, chevY, 15.0f, Color.FromArgb(235, 36, 36, 38));
                            r.DrawCircle(chevX, chevY, 15.0f, Color.FromArgb(46, 255, 255, 255), 1.0f);
                            r.DrawLucideIcon("chevron-right", chevX, chevY, 14.0f, theme.TextPrimary);
                            r.AddHitRegion("shelf-next", chevRect, () =>
                            {
                                _shelfPageOffset = (_shelfPageOffset + 1) % state.ShelfFiles.Count;
                            });
                        }
                    }
                    break;
                }

                case PanelId.Clipboard:
                {
                    (string label, ClipboardCategory cat, float w)[] chips =
                    {
                        ("All",      ClipboardCategory.All,      42.0f),
                        ("Text",     ClipboardCategory.Text,     52.0f),
                        ("Images",   ClipboardCategory.Images,   66.0f),
                        ("Snippets", ClipboardCategory.Snippets, 78.0f)
                    };
                    float chipX = bodyLeft;
                    for (int c = 0; c < chips.Length; ++c)
                    {
                        var chip = new RectangleF(chipX, bodyTop - 2.0f, chips[c].w, 25.0f);
                        bool act = state.ActiveClipCat == chips[c].cat;
                        float chHov = EaseHover(state, $"clip-chip-{c}", r.IsHovered(chip, state.PointerDipX, state.PointerDipY));
                        r.FillRoundedRect(chip, 12.5f, act ? theme.TextPrimary : Color.FromArgb((int)(24 + 18 * chHov), 255, 255, 255));
                        r.DrawTextStr(chips[c].label, chip, 11.8f, act,
                            act ? Color.FromArgb(255, 16, 16, 18) : Color.FromArgb(230, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B),
                            hAlign: StringAlignment.Center);
                        ClipboardCategory capCat = chips[c].cat;
                        r.AddHitRegion($"clip-c-{c}", chip, () =>
                        {
                            state.ActiveClipCat = capCat;
                            state.ClipboardScrollOffset = 0;
                        });
                        chipX += chips[c].w + 7.0f;
                    }

                    r.DrawTextStr("Clear", new RectangleF(bodyLeft + bodyW - 82.0f, bodyTop + 1.0f, 52.0f, 20.0f), 11.8f, false, theme.TextMuted, hAlign: StringAlignment.Far);
                    r.AddHitRegion("clip-clear", new RectangleF(bodyLeft + bodyW - 82.0f, bodyTop - 2.0f, 54.0f, 26.0f),
                        () => { state.ClipboardHistory.RemoveAll(e => !e.IsPinned && e.Category != ClipboardCategory.Snippets); state.ClipboardScrollOffset = 0; });
                    r.DrawLucideIcon("layout-grid", bodyLeft + bodyW - 14.0f, bodyTop + 10.0f, 14.0f, theme.TextMuted);

                    var filtered = new List<ClipboardEntry>();
                    foreach (var entry in state.ClipboardHistory)
                    {
                        if (state.ActiveClipCat == ClipboardCategory.Snippets)
                        {
                            if (entry.Category != ClipboardCategory.Snippets && !entry.IsPinned) continue;
                        }
                        else if (state.ActiveClipCat != ClipboardCategory.All && entry.Category != state.ActiveClipCat)
                        {
                            continue;
                        }
                        filtered.Add(entry);
                    }
                    if (state.ClipboardScrollOffset >= filtered.Count) state.ClipboardScrollOffset = 0;
                    var shown = new List<ClipboardEntry>();
                    for (int k = state.ClipboardScrollOffset; k < filtered.Count && shown.Count < 3; ++k)
                    {
                        shown.Add(filtered[k]);
                    }

                    float cardGap = 10.0f;
                    float cardW = (bodyW - cardGap * 2.0f) / 3.0f;
                    float cardH = Math.Clamp((top + height - 10.0f) - (bodyTop + 34.0f), 88.0f, Math.Max(138.0f, height - 86.0f));
                    long nowClipMs = ConfigManager.GetTickMs();

                    for (int i = 0; i < shown.Count; ++i)
                    {
                        var item = shown[i];
                        float cx = bodyLeft + i * (cardW + cardGap);
                        var baseCard = new RectangleF(cx, bodyTop + 34.0f, cardW, cardH);
                        float cHov = EaseHover(state, $"clip-card-{i}", r.IsHovered(baseCard, state.PointerDipX, state.PointerDipY));
                        var card = new RectangleF(baseCard.X, baseCard.Y - 1.8f * cHov, baseCard.Width, baseCard.Height);
                        r.FillRoundedRect(card, 15.0f, Color.FromArgb((int)(22 + 16 * cHov), 255, 255, 255));

                        // Register full-card click FIRST (including top colored header!) so clicking anywhere
                        // on a card copies it back to the active clipboard; the top-right star button is
                        // registered AFTER so it still intercepts pin clicks cleanly.
                        ClipboardEntry capCopy = item;
                        r.AddHitRegion($"clip-row-{i}", baseCard, () =>
                        {
                            if (CopyClipboardEntryNow(capCopy))
                            {
                                foreach (var e in state.ClipboardHistory) e.IsCurrent = false;
                                capCopy.IsCurrent = true;
                                capCopy.TimestampMs = ConfigManager.GetTickMs();
                                int idx = state.ClipboardHistory.IndexOf(capCopy);
                                if (idx > 0)
                                {
                                    state.ClipboardHistory.RemoveAt(idx);
                                    state.ClipboardHistory.Insert(0, capCopy);
                                }
                                _clipCopiedEntry = capCopy;
                                _clipCopiedUntilMs = ConfigManager.GetTickMs() + 1400;
                                WindowsSystemHooks.RequestUiWake();
                            }
                        });

                        bool justCopied = ReferenceEquals(_clipCopiedEntry, item) && nowClipMs < _clipCopiedUntilMs;
                        Color headBg, headInk;
                        string headIcon, headLabel;
                        // Testing-HUD exact category header tints
                        switch (item.Category)
                        {
                            case ClipboardCategory.Images:
                                headBg = Color.FromArgb(255, 46, 139, 78); headInk = Color.White;
                                headIcon = "image"; headLabel = "Image"; break;
                            case ClipboardCategory.Files:
                                headBg = Color.FromArgb(255, 184, 124, 30); headInk = Color.White;
                                headIcon = item.FilePaths.Count == 1 ? "file-text" : "folder";
                                headLabel = item.FilePaths.Count == 1 ? "File" : "Files"; break;
                            case ClipboardCategory.Links:
                                headBg = Color.FromArgb(255, 42, 104, 138); headInk = Color.White;
                                headIcon = "globe"; headLabel = "Link"; break;
                            case ClipboardCategory.Snippets:
                                headBg = Color.FromArgb(255, 28, 107, 88); headInk = Color.White;
                                headIcon = "star"; headLabel = "Snippet"; break;
                            default:
                                string rawTrim = (item.Text ?? "").Trim();
                                bool isHexCol = rawTrim.StartsWith("#") && (rawTrim.Length == 7 || rawTrim.Length == 4);
                                headBg = isHexCol
                                    ? Color.FromArgb(255, 158, 42, 75)
                                    : (item.IsPinned ? Color.FromArgb(255, 28, 107, 88) : Color.FromArgb(255, 36, 36, 40));
                                headInk = Color.White;
                                headIcon = isHexCol ? "sun" : "file-text";
                                headLabel = isHexCol ? "Colour" : (item.IsPinned ? "Snippet" : "Text"); break;
                        }
                        if (justCopied)
                        {
                            headBg = Color.FromArgb(255, 40, 175, 86);
                            headIcon = "check";
                            headLabel = "Copied";
                        }

                        // Header band (28 DIP)
                        r.FillRoundedRect(new RectangleF(card.X, card.Y, card.Width, 28.0f), 15.0f, headBg);
                        r.FillRoundedRect(new RectangleF(card.X, card.Y + 14.0f, card.Width, 14.0f), 0.0f, headBg);
                        r.DrawLucideIcon(headIcon, card.X + 15.0f, card.Y + 14.0f, 13.5f, headInk);
                        r.DrawTextStr(headLabel, new RectangleF(card.X + 26.0f, card.Y, card.Width - 76.0f, 28.0f), 12.2f, true, headInk);

                        // Bookmark/Pin toggle on text/link/snippet cards
                        bool canPin = item.Category == ClipboardCategory.Text || item.Category == ClipboardCategory.Links || item.Category == ClipboardCategory.Snippets;
                        if (canPin)
                        {
                            var pinRect = new RectangleF(card.Right - 26.0f, card.Y + 3.0f, 22.0f, 22.0f);
                            Color pinCol = item.IsPinned ? Color.FromArgb(255, 255, 204, 0) : Color.FromArgb(165, 255, 255, 255);
                            r.DrawLucideIcon("star", pinRect.X + 11.0f, pinRect.Y + 11.0f, 12.5f, pinCol);
                            ClipboardEntry capPin = item;
                            r.AddHitRegion($"clip-pin-{i}", pinRect, () =>
                            {
                                capPin.IsPinned = !capPin.IsPinned;
                                ConfigManager.FlushPersistentCollectionsIfChanged(state);
                            });
                        }
                        else
                        {
                            long age = item.TimestampMs > 0 ? Math.Max(0, (ConfigManager.GetTickMs() - item.TimestampMs) / 1000) : -1;
                            string when = age < 0 ? "" : age < 60 ? "Now" : age < 3600 ? $"{age / 60}m" : $"{age / 3600}h";
                            r.DrawTextStr(when, new RectangleF(card.Right - 46.0f, card.Y, 38.0f, 28.0f), 10.8f, age >= 0 && age < 60,
                                Color.FromArgb(230, 255, 255, 255), hAlign: StringAlignment.Far);
                        }

                        string imageDims = "Image";
                        if (item.Category == ClipboardCategory.Images)
                        {
                            var shot = new RectangleF(card.X, card.Y + 28.0f, card.Width, card.Height - 50.0f);
                            bool drew = false;
                            using (var clipPath = RoundedRectPath(card, 15.0f))
                            {
                                using Region prev = r.G.Clip;
                                r.G.SetClip(clipPath, CombineMode.Intersect);
                                if (!string.IsNullOrEmpty(item.ImagePath) && File.Exists(item.ImagePath))
                                {
                                    try
                                    {
                                        using var img = Image.FromFile(item.ImagePath);
                                        r.G.DrawImage(img, shot);
                                        imageDims = $"{img.Width} \u00D7 {img.Height}";
                                        drew = true;
                                    }
                                    catch { drew = false; }
                                }
                                if (!drew)
                                {
                                    r.FillRoundedRect(shot, 0.0f, Color.FromArgb(18, 255, 255, 255));
                                    r.DrawLucideIcon(headIcon, shot.X + shot.Width * 0.5f, shot.Y + shot.Height * 0.5f, 24.0f, headInk);
                                }
                                r.FillRoundedRect(new RectangleF(card.X, card.Bottom - 22.0f, card.Width, 22.0f), 0.0f, Color.FromArgb(225, 16, 16, 18));
                                r.G.Clip = prev;
                            }
                        }
                        else if (item.Category == ClipboardCategory.Files)
                        {
                            bool single = item.FilePaths.Count == 1;
                            string singleName = single ? Path.GetFileName(item.FilePaths[0]) : "";
                            string fileTitle = single
                                ? (!string.IsNullOrWhiteSpace(item.Preview) && item.Preview != singleName
                                    ? item.Preview
                                    : Path.GetFileNameWithoutExtension(singleName))
                                : $"{Math.Max(1, item.FilePaths.Count)} files";
                            r.DrawLucideIcon(single ? "file-text" : "folder", card.X + 24.0f, card.Y + 52.0f, 22.0f, headInk);
                            r.DrawTextStr(fileTitle, new RectangleF(card.X + 12.0f, card.Y + 72.0f, card.Width - 24.0f, 20.0f), 12.8f, true, theme.TextPrimary);
                            if (item.FilePaths.Count > 0)
                                r.DrawTextStr(EndEllipsis(Path.GetFileName(item.FilePaths[0]), 18), new RectangleF(card.X + 12.0f, card.Y + 94.0f, card.Width - 24.0f, 18.0f),
                                    11.4f, false, theme.TextMuted);
                        }
                        else
                        {
                            string body = string.IsNullOrWhiteSpace(item.Preview) ? item.Text : item.Preview;
                            string trimmed = (body ?? "").Trim();
                            if (trimmed.StartsWith("#") && (trimmed.Length == 7 || trimmed.Length == 4))
                            {
                                try
                                {
                                    Color swatch = ColorTranslator.FromHtml(trimmed);
                                    r.FillRoundedRect(new RectangleF(card.X + 12.0f, card.Y + 38.0f, card.Width - 24.0f, 48.0f), 10.0f, swatch);
                                    r.DrawTextStr(trimmed.ToUpperInvariant(), new RectangleF(card.X + 12.0f, card.Y + 90.0f, card.Width - 24.0f, 18.0f), 12.4f, true, theme.TextPrimary, mono: true);
                                }
                                catch
                                {
                                    r.DrawTextStr(body, new RectangleF(card.X + 12.0f, card.Y + 36.0f, card.Width - 24.0f, card.Height - 62.0f), 12.4f, false, theme.TextPrimary, noWrap: false);
                                }
                            }
                            else
                            {
                                r.DrawTextStr(body, new RectangleF(card.X + 12.0f, card.Y + 36.0f, card.Width - 24.0f, card.Height - 62.0f), 12.4f, false,
                                    theme.TextPrimary, noWrap: false);
                            }
                        }

                        string footer = item.Category == ClipboardCategory.Images
                            ? imageDims
                            : (!string.IsNullOrWhiteSpace(item.SourceInfo) ? item.SourceInfo : $"{(item.Text?.Length ?? 0)} chars");
                        r.DrawTextStr(footer, new RectangleF(card.X + 12.0f, card.Bottom - 20.0f, card.Width - 24.0f, 17.0f), 11.2f, false,
                            item.Category == ClipboardCategory.Images ? theme.TextPrimary : theme.TextMuted);

                        if (item.IsCurrent)
                        {
                            r.DrawRoundedRect(card, 15.0f, Color.FromArgb(235, 245, 245, 247), 1.5f);
                        }
                    }

                    if (shown.Count == 0)
                    {
                        var emptyClip = new RectangleF(bodyLeft, bodyTop + 34.0f, bodyW, Math.Max(118.0f, height - 86.0f));
                        r.FillRoundedRect(emptyClip, 15.0f, Color.FromArgb(14, 255, 255, 255));
                        string emptyMsg = state.ActiveClipCat == ClipboardCategory.Snippets
                            ? "No snippets yet \u2014 bookmark a text card or add snippets in Settings."
                            : "Copy anything \u2014 Ctrl+C and it lands here. Pin the ones you need to keep.";
                        r.DrawLucideIcon(state.ActiveClipCat == ClipboardCategory.Snippets ? "star" : "clipboard",
                            emptyClip.X + emptyClip.Width * 0.5f, emptyClip.Y + 34.0f, 22.0f, theme.TextFaint);
                        r.DrawTextStr(emptyMsg, new RectangleF(emptyClip.X + 24.0f, emptyClip.Y + 56.0f, emptyClip.Width - 48.0f, 44.0f),
                            12.4f, false, theme.TextMuted, hAlign: StringAlignment.Center, vAlign: StringAlignment.Near, noWrap: false);
                    }
                    else if (filtered.Count > 3)
                    {
                        float chevX = bodyLeft + bodyW - 14.0f, chevY = bodyTop + 34.0f + cardH * 0.5f;
                        var chevRect = new RectangleF(chevX - 16.0f, chevY - 16.0f, 32.0f, 32.0f);
                        r.FillCircle(chevX, chevY, 16.0f, Color.FromArgb(238, 34, 34, 38));
                        r.DrawCircle(chevX, chevY, 16.0f, Color.FromArgb(46, 255, 255, 255), 1.0f);
                        r.DrawLucideIcon("chevron-right", chevX, chevY, 15.0f, theme.TextPrimary);
                        r.AddHitRegion("clip-next", chevRect, () =>
                        {
                            state.ClipboardScrollOffset = (state.ClipboardScrollOffset + 1) % filtered.Count;
                        });
                    }
                    break;
                }

                case PanelId.Widgets:
                {
                    if (state.ShowRemindersInWidgets)
                    {
                        // In-notch Reminders manager + built-in inline New Reminder composer (ZERO separate popup window!)
                        if (state.ReminderComposerOpen)
                        {
                            r.DrawTextStr("New reminder", new RectangleF(bodyLeft, bodyTop, 160, 22), 13.5f, true, theme.TextPrimary);
                            var cancelBtn = new RectangleF(bodyLeft + bodyW - 66, bodyTop - 1, 66, 24);
                            r.FillRoundedRect(cancelBtn, 12, Color.FromArgb(28, 255, 255, 255));
                            r.DrawTextStr("Cancel", cancelBtn, 10.6f, true, theme.TextMuted, hAlign: StringAlignment.Center);
                            r.AddHitRegion("rem-cancel", cancelBtn, () =>
                            {
                                state.ReminderComposerOpen = false;
                                state.ReminderDraftTitle = "";
                            });

                            // Inline text input box with blinking caret
                            var inputBox = new RectangleF(bodyLeft, bodyTop + 32, bodyW, 38);
                            r.FillRoundedRect(inputBox, 12, Color.FromArgb(30, 255, 255, 255));
                            r.DrawRoundedRect(inputBox, 12, theme.Accent, 1.3f);
                            bool blinkOn = ((int)(timeSec * 2.2f) % 2) == 0;
                            string draft = state.ReminderDraftTitle ?? "";
                            string displayTxt = string.IsNullOrEmpty(draft)
                                ? "Type reminder title..."
                                : draft + (blinkOn ? "|" : "");
                            r.DrawTextStr(displayTxt, new RectangleF(inputBox.X + 12, inputBox.Y, inputBox.Width - 24, inputBox.Height),
                                12.6f, !string.IsNullOrEmpty(draft), string.IsNullOrEmpty(draft) ? theme.TextFaint : theme.TextPrimary);

                            // Time preset chips: 10m, 30m, 1h, 2h
                            (string lbl, int mins)[] presets = { ("10m", 10), ("30m", 30), ("1h", 60), ("2h", 120) };
                            float px = bodyLeft;
                            float pyRow = bodyTop + 80;
                            for (int p = 0; p < presets.Length; ++p)
                            {
                                var pRect = new RectangleF(px, pyRow, 48, 26);
                                bool sel = state.ReminderDraftMinutes == presets[p].mins;
                                r.FillRoundedRect(pRect, 13, sel ? theme.Accent : Color.FromArgb(24, 255, 255, 255));
                                r.DrawTextStr(presets[p].lbl, pRect, 10.8f, true,
                                    sel ? ThemeSpec.AdaptiveInkForBackground(theme.Accent) : theme.TextPrimary, hAlign: StringAlignment.Center);
                                int capMins = presets[p].mins;
                                r.AddHitRegion($"rem-p-{p}", pRect, () => state.ReminderDraftMinutes = capMins);
                                px += 54;
                            }

                            var saveBtn = new RectangleF(bodyLeft + bodyW - 88, pyRow, 88, 26);
                            bool canSave = !string.IsNullOrWhiteSpace(draft);
                            r.FillRoundedRect(saveBtn, 13, canSave ? theme.TextPrimary : Color.FromArgb(40, 255, 255, 255));
                            r.DrawTextStr("Save", saveBtn, 11.2f, true,
                                canSave ? ThemeSpec.AdaptiveInkForBackground(theme.TextPrimary) : theme.TextMuted, hAlign: StringAlignment.Center);
                            r.AddHitRegion("rem-save", saveBtn, () =>
                            {
                                string title = (state.ReminderDraftTitle ?? "").Trim();
                                if (!string.IsNullOrWhiteSpace(title))
                                {
                                    state.Reminders.Add(new ReminderItem
                                    {
                                        Id = ConfigManager.GetTickMs(),
                                        Title = title,
                                        DueTimestampMs = DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, state.ReminderDraftMinutes)).ToUnixTimeMilliseconds()
                                    });
                                    ConfigManager.FlushPersistentCollectionsIfChanged(state);
                                    state.ReminderDraftTitle = "";
                                    state.ReminderComposerOpen = false;
                                }
                            });
                            break;
                        }

                        r.DrawTextStr("Reminders", new RectangleF(bodyLeft, bodyTop, 140, 22), 13.5f, true, theme.TextPrimary);
                        var addRemBtn = new RectangleF(bodyLeft + bodyW - 144, bodyTop - 1, 74, 24);
                        r.FillRoundedRect(addRemBtn, 12, theme.TextPrimary);
                        r.DrawTextStr("+ New", addRemBtn, 10.8f, true, ThemeSpec.AdaptiveInkForBackground(theme.TextPrimary), hAlign: StringAlignment.Center);
                        r.AddHitRegion("rem-add", addRemBtn, () =>
                        {
                            state.ReminderDraftTitle = "";
                            state.ReminderDraftMinutes = 30;
                            state.ReminderComposerOpen = true;
                        });
                        var backBtn = new RectangleF(bodyLeft + bodyW - 64, bodyTop - 1, 64, 24);
                        r.FillRoundedRect(backBtn, 12, Color.FromArgb(26, 255, 255, 255));
                        r.DrawTextStr("\u2190 Back", backBtn, 10.6f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.AddHitRegion("rem-back", backBtn, () =>
                        {
                            state.ReminderComposerOpen = false;
                            state.ShowRemindersInWidgets = false;
                        });

                        if (state.Reminders.Count == 0)
                        {
                            var emptyBox = new RectangleF(bodyLeft, bodyTop + 34, bodyW, 92);
                            r.FillRoundedRect(emptyBox, 14, Color.FromArgb(18, 255, 255, 255));
                            r.DrawTextStr("No reminders yet \u00B7 Synced with OpenPixel Deck", emptyBox, 11.0f, false, theme.TextMuted, hAlign: StringAlignment.Center);
                        }
                        else
                        {
                            int remShown = Math.Min(3, state.Reminders.Count);
                            for (int ri = 0; ri < remShown; ++ri)
                            {
                                var rem = state.Reminders[ri];
                                var rowR = new RectangleF(bodyLeft, bodyTop + 30 + ri * 36, bodyW, 31);
                                r.FillRoundedRect(rowR, 10, Color.FromArgb(22, 255, 255, 255));
                                r.DrawLucideIcon("bell", rowR.X + 14, rowR.Y + 15.5f, 12.0f, theme.Accent);
                                r.DrawTextStr(rem.Title, new RectangleF(rowR.X + 28, rowR.Y + 6, rowR.Width - 64, 18), 11.0f, false, theme.TextPrimary);
                                var delR = new RectangleF(rowR.Right - 28, rowR.Y + 5, 22, 21);
                                r.DrawTextStr("\u00D7", delR, 12.5f, false, theme.TextMuted, hAlign: StringAlignment.Center);
                                int capR = ri;
                                r.AddHitRegion($"rem-del-{ri}", delR, () =>
                                {
                                    if (capR < state.Reminders.Count)
                                    {
                                        state.Reminders.RemoveAt(capR);
                                        ConfigManager.FlushPersistentCollectionsIfChanged(state);
                                    }
                                });
                            }
                        }
                        break;
                    }

                    // Dedicated full-screen view when a pinned widget tab is selected from the top bar
                    if (!string.IsNullOrEmpty(state.ActivePinnedWidgetId))
                    {
                        string pwid = state.ActivePinnedWidgetId;
                        float hdrY = bodyTop;
                        r.DrawLucideIcon(GetWidgetIconName(pwid), bodyLeft + 8.0f, hdrY + 10.0f, 13.0f, theme.Accent);
                        r.DrawTextStr(GetWidgetDisplayName(pwid), new RectangleF(bodyLeft + 20.0f, hdrY, bodyW - 96.0f, 20.0f), 10.2f, true, theme.TextPrimary);

                        var unpinBtn = new RectangleF(bodyLeft + bodyW - 56.0f, hdrY, 56.0f, 20.0f);
                        r.FillRoundedRect(unpinBtn, 7.0f, Color.FromArgb(28, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                        r.DrawTextStr("Unpin", unpinBtn, 8.6f, true, theme.TextMuted, hAlign: StringAlignment.Center);
                        string capPwid = pwid;
                        r.AddHitRegion("pinw-unpin", unpinBtn, () =>
                        {
                            state.TogglePinnedNotchWidget(capPwid);
                            ConfigManager.SaveAtomic(state);
                        });

                        float pageH = Math.Max(120.0f, height - 74.0f);
                        var fullSlot = new RectangleF(bodyLeft, bodyTop + 24.0f, bodyW, pageH);
                        RenderIslandWidgetSlot(r, state, s, theme, pwid, fullSlot, onToggleDesktopWidget);
                        break;
                    }

                    var chosen = (s.IslandWidgets != null && s.IslandWidgets.Count > 0)
                        ? s.IslandWidgets
                        : new List<string> { "calendar", "focus", "weather", "stats" };

                    if (s.WidgetsTabbedMode)
                    {
                        // Individual-widget tabbed pages: each widget gets its own full-size page inside the notch!
                        int tabCount = Math.Min(6, chosen.Count);
                        int activeTab = Math.Clamp(s.ActiveWidgetTabIndex, 0, Math.Max(0, tabCount - 1));
                        float tx = bodyLeft;
                        float tabYRow = bodyTop;
                        float modeBtnW = 46.0f;
                        float remBtnW = 24.0f;
                        float maxTabRight = bodyLeft + bodyW - modeBtnW - remBtnW - 10.0f;

                        for (int ti = 0; ti < tabCount && tx < maxTabRight - 36.0f; ++ti)
                        {
                            string wid = chosen[ti];
                            string wLabel = wid switch
                            {
                                "calendar" => "Calendar",
                                "focus" => "Focus",
                                "weather" => "Weather",
                                "stats" => "Stats",
                                "clock" or "worldclock" => "Clock",
                                "todo" => "To-Do",
                                "photos" => "Photos",
                                "batteries" => "Battery",
                                "dayclock" => "Date",
                                _ => wid
                            };
                            float pillW = Math.Clamp(wLabel.Length * 6.4f + 16.0f, 44.0f, 76.0f);
                            if (tx + pillW > maxTabRight) break;
                            var pillR = new RectangleF(tx, tabYRow, pillW, 21.0f);
                            bool isSel = ti == activeTab;
                            r.FillRoundedRect(pillR, 8.0f, isSel ? theme.Accent : Color.FromArgb(24, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                            r.DrawTextStr(wLabel, pillR, 8.8f, isSel, isSel ? ThemeSpec.AdaptiveInkForBackground(theme.Accent) : theme.TextPrimary, hAlign: StringAlignment.Center);
                            int capTi = ti;
                            r.AddHitRegion($"wtab-{capTi}", pillR, () => { s.ActiveWidgetTabIndex = capTi; });
                            tx += pillW + 4.0f;
                        }

                        // Reminder bell chip + Grid switch chip on the right
                        var remChip = new RectangleF(bodyLeft + bodyW - modeBtnW - remBtnW - 4.0f, tabYRow, remBtnW, 21.0f);
                        r.FillRoundedRect(remChip, 8.0f, Color.FromArgb(24, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                        r.DrawLucideIcon("bell", remChip.X + remChip.Width * 0.5f, remChip.Y + remChip.Height * 0.5f, 11.5f, theme.TextPrimary);
                        r.AddHitRegion("w-bell", remChip, () => { state.ShowRemindersInWidgets = true; });

                        var gridChip = new RectangleF(bodyLeft + bodyW - modeBtnW, tabYRow, modeBtnW, 21.0f);
                        r.FillRoundedRect(gridChip, 8.0f, Color.FromArgb(24, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                        r.DrawTextStr("Grid", gridChip, 8.6f, true, theme.TextMuted, hAlign: StringAlignment.Center);
                        r.AddHitRegion("w-mode-grid", gridChip, () =>
                        {
                            s.WidgetsTabbedMode = false;
                            ConfigManager.SaveAtomic(state);
                        });

                        float pageH = Math.Max(120.0f, height - 74.0f);
                        var fullSlot = new RectangleF(bodyLeft, bodyTop + 26.0f, bodyW, pageH);
                        RenderIslandWidgetSlot(r, state, s, theme, chosen[activeTab], fullSlot, onToggleDesktopWidget);
                        break;
                    }

                    // 2x2 Draggable & Customizable Island Widgets Grid (drag any tile onto another to reorder)
                    RectangleF[] slots = GetIslandWidgetSlotRects(bodyLeft, bodyTop, bodyW, height);

                    int count = Math.Min(4, chosen.Count);
                    for (int idx = 0; idx < count; ++idx)
                    {
                        var slotR = slots[idx];
                        bool isDraggingThis = state.DraggingWidgetSlot == idx;
                        bool isDropTarget = state.DraggingWidgetSlot >= 0 && state.HoverDropWidgetSlot == idx && state.DraggingWidgetSlot != idx;
                        float wHov = EaseHover(state, $"wslot-{idx}", r.IsHovered(slotR, state.PointerDipX, state.PointerDipY));
                        var drawSlot = isDraggingThis
                            ? new RectangleF(slotR.X, slotR.Y - 2.0f, slotR.Width, slotR.Height)
                            : new RectangleF(slotR.X, slotR.Y - 1.0f * wHov, slotR.Width, slotR.Height);

                        RenderIslandWidgetSlot(r, state, s, theme, chosen[idx], drawSlot, onToggleDesktopWidget);

                        if (isDropTarget)
                        {
                            r.DrawRoundedRect(drawSlot, 14.0f, theme.Accent, 2.0f);
                        }
                        else if (isDraggingThis)
                        {
                            r.DrawRoundedRect(drawSlot, 14.0f, Color.FromArgb(180, 255, 255, 255), 1.6f);
                        }
                        else if (wHov > 0.05f)
                        {
                            r.DrawRoundedRect(drawSlot, 14.0f, Color.FromArgb((int)(48 * wHov), 255, 255, 255), 1.0f);
                        }
                    }

                    // Subtle "Tabs" toggle chip in top-right of grid to switch to individual widget pages
                    // Anchored to the right edge: a longer translated word grows leftwards.
                    float tabsW = 42.0f + TranslatedExtra(r, state, "Tabs", 8.0f, true);
                    var tabsChip = new RectangleF(bodyLeft + bodyW - tabsW, bodyTop - 1.0f, tabsW, 18.0f);
                    r.FillRoundedRect(tabsChip, 7.0f, Color.FromArgb(165, 16, 17, 22));
                    r.DrawRoundedRect(tabsChip, 7.0f, Color.FromArgb(46, 255, 255, 255), 0.9f);
                    r.DrawTextStr("Tabs", tabsChip, 8.0f, true, Color.FromArgb(230, 240, 240, 245), hAlign: StringAlignment.Center);
                    r.AddHitRegion("w-mode-tabs", tabsChip, () =>
                    {
                        s.WidgetsTabbedMode = true;
                        ConfigManager.SaveAtomic(state);
                    });

                    // Central floating reminder bell: opens Reminders view synced with OpenPixel Deck
                    float bellCx = bodyLeft + bodyW * 0.5f;
                    float bellCy = slots[0].Bottom + 5.0f;
                    r.FillCircle(bellCx, bellCy, 23.0f, theme.IsLight ? Color.FromArgb(255, 236, 236, 238) : Color.FromArgb(255, 11, 11, 12));
                    r.FillCircle(bellCx, bellCy, 19.5f, theme.IsLight ? Color.FromArgb(255, 222, 222, 226) : Color.FromArgb(255, 34, 34, 36));
                    r.DrawCircle(bellCx, bellCy, 19.5f, Color.FromArgb(52, 255, 255, 255), 1.0f);
                    r.DrawLucideIcon("bell", bellCx, bellCy, 16.5f, theme.TextPrimary);
                    r.AddHitRegion("w-bell", new RectangleF(bellCx - 21, bellCy - 21, 42, 42), () =>
                    {
                        state.ShowRemindersInWidgets = true;
                    });
                    break;
                }

                case PanelId.Controls:
                {
                    if (state.ShowControlsEasySnap)
                    {
                        float backW = MeasureButtonWidth(r, state, "Controls", 10.0f, true, 22.0f, 74.0f, 120.0f);
                        r.DrawTextStr("Easy Snap", new RectangleF(bodyLeft, bodyTop - 2.0f, Math.Max(100.0f, bodyW - backW - 10.0f), 24.0f),
                            14.5f, true, theme.TextPrimary);

                        var backBtn = new RectangleF(bodyLeft + bodyW - backW, bodyTop - 1.0f, backW, 24.0f);
                        float bHov = EaseHover(state, "c-snap-back", r.IsHovered(backBtn, state.PointerDipX, state.PointerDipY));
                        r.FillRoundedRect(backBtn, 12.0f, Color.FromArgb((int)(24 + 22 * bHov), 255, 255, 255));
                        r.DrawTextStr("Controls", backBtn, 10.0f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.AddHitRegion("c-snap-back", backBtn, () =>
                        {
                            state.ShowControlsEasySnap = false;
                            WindowsSystemHooks.RequestUiWake();
                        });

                        // Row 1: Master toggle + Shortcut selector
                        float r1Y = bodyTop + 28.0f;
                        var enBtn = new RectangleF(bodyLeft, r1Y, 96.0f, 26.0f);
                        r.FillRoundedRect(enBtn, 13.0f, s.EasySnapEnabled ? theme.Accent : Color.FromArgb(26, 255, 255, 255));
                        r.DrawTextStr(s.EasySnapEnabled ? "Snap: ON" : "Snap: OFF", enBtn, 9.6f, true,
                            s.EasySnapEnabled ? ThemeSpec.AdaptiveInkForBackground(theme.Accent) : theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.AddHitRegion("c-snap-en", enBtn, () =>
                        {
                            s.EasySnapEnabled = !s.EasySnapEnabled;
                            ConfigManager.SaveAtomic(state);
                            WindowsSystemHooks.RequestUiWake();
                        });

                        EasySnapShortcut[] shortcuts = { EasySnapShortcut.Shift, EasySnapShortcut.Ctrl, EasySnapShortcut.Alt, EasySnapShortcut.RightClick, EasySnapShortcut.Always };
                        float scX = bodyLeft + 104.0f;
                        float scGap = 4.0f;
                        float scW = (bodyW - 104.0f - scGap * (shortcuts.Length - 1)) / shortcuts.Length;
                        for (int i = 0; i < shortcuts.Length; ++i)
                        {
                            var scRect = new RectangleF(scX + i * (scW + scGap), r1Y, scW, 26.0f);
                            bool act = s.EasySnapShortcut == shortcuts[i];
                            r.FillRoundedRect(scRect, 13.0f, act ? Color.FromArgb(230, theme.Accent.R, theme.Accent.G, theme.Accent.B) : Color.FromArgb(22, 255, 255, 255));
                            string lbl = shortcuts[i] == EasySnapShortcut.RightClick ? "R-Click" : EasySnapService.ShortcutDisplayName(shortcuts[i]);
                            r.DrawTextStr(lbl, scRect, 8.6f, act, act ? ThemeSpec.AdaptiveInkForBackground(theme.Accent) : theme.TextMuted, hAlign: StringAlignment.Center);
                            EasySnapShortcut capSc = shortcuts[i];
                            r.AddHitRegion($"c-snap-sc-{i}", scRect, () =>
                            {
                                s.EasySnapShortcut = capSc;
                                ConfigManager.SaveAtomic(state);
                                WindowsSystemHooks.RequestUiWake();
                            });
                        }

                        // Row 2: Per-monitor selector pills + Preview button
                        Screen[] screens = Screen.AllScreens;
                        if (screens.Length == 0) screens = new[] { Screen.PrimaryScreen };
                        state.EasySnapSelectedMonitorIdx = Math.Clamp(state.EasySnapSelectedMonitorIdx, 0, screens.Length - 1);
                        Screen selScreen = screens[state.EasySnapSelectedMonitorIdx];
                        var monCfg = EasySnapService.GetOrCreateMonitorConfig(s, selScreen.DeviceName);

                        float r2Y = r1Y + 34.0f;
                        float mx = bodyLeft;
                        for (int m = 0; m < Math.Min(4, screens.Length); ++m)
                        {
                            float mw = 74.0f;
                            var mRect = new RectangleF(mx, r2Y, mw, 24.0f);
                            bool mAct = m == state.EasySnapSelectedMonitorIdx;
                            r.FillRoundedRect(mRect, 12.0f, mAct ? Color.FromArgb(62, theme.Accent.R, theme.Accent.G, theme.Accent.B) : Color.FromArgb(22, 255, 255, 255));
                            r.DrawTextStr($"Mon {m + 1}", mRect, 9.0f, mAct, mAct ? theme.TextPrimary : theme.TextMuted, hAlign: StringAlignment.Center);
                            int capM = m;
                            r.AddHitRegion($"c-snap-mon-{m}", mRect, () =>
                            {
                                state.EasySnapSelectedMonitorIdx = capM;
                                EasySnapService.PreviewMonitorLayout(state, screens[capM]);
                                WindowsSystemHooks.RequestUiWake();
                            });
                            mx += mw + 6.0f;
                        }

                        var monEnBtn = new RectangleF(bodyLeft + bodyW - 134.0f, r2Y, 64.0f, 24.0f);
                        r.FillRoundedRect(monEnBtn, 12.0f, monCfg.Enabled ? Color.FromArgb(56, 48, 209, 88) : Color.FromArgb(26, 255, 255, 255));
                        r.DrawTextStr(monCfg.Enabled ? "Active" : "Muted", monEnBtn, 8.6f, true,
                            monCfg.Enabled ? Color.FromArgb(255, 118, 255, 156) : theme.TextMuted, hAlign: StringAlignment.Center);
                        r.AddHitRegion("c-snap-mon-en", monEnBtn, () =>
                        {
                            monCfg.Enabled = !monCfg.Enabled;
                            ConfigManager.SaveAtomic(state);
                            WindowsSystemHooks.RequestUiWake();
                        });

                        var prevBtn = new RectangleF(bodyLeft + bodyW - 64.0f, r2Y, 64.0f, 24.0f);
                        r.FillRoundedRect(prevBtn, 12.0f, Color.FromArgb(28, 255, 255, 255));
                        r.DrawTextStr("Preview", prevBtn, 8.6f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.AddHitRegion("c-snap-prev", prevBtn, () => EasySnapService.PreviewMonitorLayout(state, selScreen));

                        // Row 3 & 4: 8 per-monitor layout presets (4x2 grid)
                        EasySnapLayoutPreset[] presets =
                        {
                            EasySnapLayoutPreset.PriorityGrid, EasySnapLayoutPreset.Columns2,
                            EasySnapLayoutPreset.Columns3, EasySnapLayoutPreset.Grid2x2,
                            EasySnapLayoutPreset.Rows2, EasySnapLayoutPreset.LeftMainRightStack,
                            EasySnapLayoutPreset.RightMainLeftStack, EasySnapLayoutPreset.FocusCenter
                        };
                        float gridY = r2Y + 32.0f;
                        float pGap = 6.0f;
                        float pw = (bodyW - pGap * 3.0f) / 4.0f;
                        float ph = 38.0f;
                        for (int i = 0; i < presets.Length; ++i)
                        {
                            int col = i % 4, row = i / 4;
                            var pr = new RectangleF(bodyLeft + col * (pw + pGap), gridY + row * (ph + pGap), pw, ph);
                            bool pAct = monCfg.Layout == presets[i];
                            r.FillRoundedRect(pr, 11.0f, pAct ? Color.FromArgb(72, theme.Accent.R, theme.Accent.G, theme.Accent.B) : Color.FromArgb(22, 255, 255, 255));
                            if (pAct) r.DrawRoundedRect(pr, 11.0f, theme.Accent, 1.2f);
                            r.DrawTextStr(EasySnapService.PresetDisplayName(presets[i]), pr, 8.8f, pAct,
                                pAct ? theme.TextPrimary : theme.TextMuted, hAlign: StringAlignment.Center);
                            EasySnapLayoutPreset capP = presets[i];
                            r.AddHitRegion($"c-snap-p-{i}", pr, () =>
                            {
                                monCfg.Layout = capP;
                                ConfigManager.SaveAtomic(state);
                                EasySnapService.PreviewMonitorLayout(state, selScreen);
                                WindowsSystemHooks.RequestUiWake();
                            });
                        }
                        break;
                    }

                    if (state.ShowControlsMixer)
                    {
                        WindowsSystemHooks.RefreshAppAudioSessions(state);
                        float backW = MeasureButtonWidth(r, state, "Controls", 10.0f, true, 22.0f, 74.0f, 120.0f);
                        r.DrawTextStr("Volume Mixer", new RectangleF(bodyLeft, bodyTop - 2.0f, Math.Max(100.0f, bodyW - backW - 10.0f), 24.0f),
                            14.5f, true, theme.TextPrimary);

                        var backBtn = new RectangleF(bodyLeft + bodyW - backW, bodyTop - 1.0f, backW, 24.0f);
                        float bHov = EaseHover(state, "c-mix-back", r.IsHovered(backBtn, state.PointerDipX, state.PointerDipY));
                        r.FillRoundedRect(backBtn, 12.0f, Color.FromArgb((int)(24 + 22 * bHov), 255, 255, 255));
                        r.DrawTextStr("Controls", backBtn, 10.0f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.AddHitRegion("c-mix-back", backBtn, () =>
                        {
                            state.ShowControlsMixer = false;
                            WindowsSystemHooks.RequestUiWake();
                        });

                        float listTop = bodyTop + 30.0f;
                        int totalApps = state.AppAudioSessions.Count;
                        if (totalApps == 0)
                        {
                            r.DrawLucideIcon("volume-2", bodyLeft + bodyW * 0.5f, listTop + 56.0f, 24.0f, theme.TextFaint, 1.6f);
                            r.DrawTextStr("No active app audio", new RectangleF(bodyLeft, listTop + 76.0f, bodyW, 20.0f),
                                12.5f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                            r.DrawTextStr("Play audio in any app to adjust its volume here.",
                                new RectangleF(bodyLeft + 16.0f, listTop + 98.0f, bodyW - 32.0f, 18.0f),
                                10.2f, false, theme.TextMuted, hAlign: StringAlignment.Center);
                        }
                        else
                        {
                            int visibleCount = Math.Min(4, totalApps);
                            int maxScroll = Math.Max(0, totalApps - visibleCount);
                            int offset = Math.Clamp(state.ControlsMixerScroll, 0, maxScroll);
                            state.ControlsMixerScroll = offset;

                            if (totalApps > visibleCount)
                            {
                                r.DrawTextStr($"{offset + 1}-{offset + visibleCount} of {totalApps} · wheel scrolls",
                                    new RectangleF(bodyLeft, bodyTop + 17.0f, bodyW - backW - 10.0f, 13.0f),
                                    8.0f, false, theme.TextMuted);
                            }

                            float rowH = 38.0f;
                            float rowGap = 6.0f;
                            for (int i = 0; i < visibleCount; ++i)
                            {
                                AppAudioSession app = state.AppAudioSessions[offset + i];
                                float ry = listTop + i * (rowH + rowGap);
                                var rowRect = new RectangleF(bodyLeft, ry, bodyW, rowH);
                                r.FillRoundedRect(rowRect, 12.0f, Color.FromArgb(theme.IsLight ? 16 : 22, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));

                                // Clickable app icon to mute/unmute
                                var iconRect = new RectangleF(rowRect.X + 8.0f, ry + 7.0f, 24.0f, 24.0f);
                                Bitmap appIcon = AppIcons.ForAppName(app.ProcessName, app.ProcessId);
                                if (appIcon != null)
                                {
                                    r.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                    try { r.G.DrawImage(appIcon, iconRect); } catch { }
                                }
                                else
                                {
                                    r.DrawLucideIcon(app.Muted ? "volume-x" : "volume-2",
                                        iconRect.X + 12.0f, iconRect.Y + 12.0f, 15.0f,
                                        app.Muted ? Color.FromArgb(255, 255, 69, 58) : theme.TextPrimary);
                                }
                                if (app.Muted)
                                {
                                    r.FillCircle(iconRect.Right - 3.0f, iconRect.Bottom - 3.0f, 4.5f, Color.FromArgb(255, 255, 69, 58));
                                }
                                int capPid = app.ProcessId;
                                string capProc = app.ProcessName;
                                r.AddHitRegion($"c-mix-m-{i}", iconRect, () => WindowsSystemHooks.ToggleAppAudioMute(state, capPid, capProc));

                                // App name
                                float nameW = Math.Clamp(bodyW * 0.28f, 88.0f, 132.0f);
                                r.DrawTextStr(app.DisplayName, new RectangleF(iconRect.Right + 8.0f, ry, nameW, rowH),
                                    11.2f, true, app.Muted ? theme.TextMuted : theme.TextPrimary);

                                // Percentage on right
                                float pctW = 42.0f;
                                float pctVal = app.Muted ? 0.0f : app.Volume01 * 100.0f;
                                r.DrawTextStr(app.Muted ? "Mute" : $"{(int)MathF.Round(pctVal)}%",
                                    new RectangleF(rowRect.Right - pctW - 8.0f, ry, pctW, rowH),
                                    10.4f, true, app.Muted ? Color.FromArgb(255, 255, 69, 58) : theme.TextMuted,
                                    mono: true, hAlign: StringAlignment.Far);

                                // Smooth draggable volume slider with circular thumb knob & hover halo
                                float slX = iconRect.Right + 8.0f + nameW + 6.0f;
                                float slW = Math.Max(60.0f, (rowRect.Right - pctW - 14.0f) - slX);
                                var slHit = new RectangleF(slX - 6.0f, ry + 4.0f, slW + 12.0f, rowH - 8.0f);
                                float slHov = EaseHover(state, $"c-mix-s-{i}", r.IsHovered(slHit, state.PointerDipX, state.PointerDipY));
                                float trackH = 5.0f + 2.0f * slHov;
                                float trackY = ry + (rowH - trackH) * 0.5f;
                                r.FillRoundedRect(new RectangleF(slX, trackY, slW, trackH), trackH * 0.5f,
                                    Color.FromArgb(46, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                                float fillFrac = app.Muted ? 0.0f : Math.Clamp(app.Volume01, 0.0f, 1.0f);
                                if (fillFrac > 0.005f)
                                {
                                    r.FillRoundedRect(new RectangleF(slX, trackY, Math.Max(trackH, slW * fillFrac), trackH),
                                        trackH * 0.5f, theme.Accent);
                                }
                                float knobX = slX + slW * fillFrac;
                                float knobY = ry + rowH * 0.5f;
                                float knobR = 5.5f + 2.0f * slHov;
                                if (slHov > 0.04f)
                                    r.FillCircle(knobX, knobY, knobR + 4.0f, Color.FromArgb((int)(52 * slHov), theme.Accent.R, theme.Accent.G, theme.Accent.B));
                                r.FillCircle(knobX, knobY, knobR, Color.White);
                                r.AddHitRegion($"c-mix-s-{i}", slHit, null, normX =>
                                    WindowsSystemHooks.SetAppAudioVolume(state, capPid, capProc, Math.Clamp(normX, 0.0f, 1.0f)));
                            }
                        }
                        break;
                    }

                    // Left: Scaled vertical pill sliders for Brightness & Volume
                    float pillW = 60.0f;
                    float pillH = Math.Max(148.0f, height - 92.0f);
                    float pillGap = 10.0f;
                    float rad = 16.0f * s.CornerRadiusScale;

                    void DrawVerticalSlider(string id, float px, float pct, string iconName, Action<float> onDrag)
                    {
                        var track = new RectangleF(px, bodyTop, pillW, pillH);
                        float slHov = EaseHover(state, id, r.IsHovered(track, state.PointerDipX, state.PointerDipY));
                        r.FillRoundedRect(track, rad, Color.FromArgb((int)(24 + 12 * slHov), 255, 255, 255));
                        float frac = Math.Clamp(pct / 100.0f, 0.0f, 1.0f);
                        float fillH = Math.Max(18.0f, pillH * frac);
                        var fillRect = new RectangleF(px, bodyTop + pillH - fillH, pillW, fillH);
                        Color fillCol = Color.FromArgb(245, 242, 242, 245);
                        r.FillRoundedRect(fillRect, rad, fillCol);
                        Color topInk = frac > 0.80f ? Color.FromArgb(255, 16, 16, 18) : theme.TextPrimary;
                        Color botInk = frac > 0.14f ? Color.FromArgb(255, 16, 16, 18) : theme.TextPrimary;
                        r.DrawTextStr($"{(int)MathF.Round(pct)}%", new RectangleF(px, bodyTop + 8, pillW, 20), 11.8f, true, topInk, mono: true, hAlign: StringAlignment.Center);
                        r.DrawLucideIcon(iconName, px + pillW * 0.5f, bodyTop + pillH - 22, 18, botInk);
                        r.AddHitRegion(id, track, null, onDrag, verticalDrag: true);
                    }

                    DrawVerticalSlider("c-br", bodyLeft, state.MonitorBrightness, "sun",
                        n => WindowsSystemHooks.SetMonitorBrightnessLevel(state, n * 100.0f, showPopup: false));
                    DrawVerticalSlider("c-vl", bodyLeft + pillW + pillGap, state.MasterOutputMuted ? 0.0f : state.MasterVolume, "volume",
                        n => WindowsSystemHooks.SetMasterVolume(state, n * 100.0f, showPopup: false));

                    // Right: Scaled 2x3 quick toggles grid
                    float rightLeft = bodyLeft + (pillW + pillGap) * 2.0f + 6.0f;
                    float rightW = (bodyLeft + bodyW) - rightLeft;
                    float tileGap = 8.0f;
                    float tileW = (rightW - tileGap * 2.0f) / 3.0f;
                    float tileH = (pillH - tileGap) * 0.5f;

                    (string label, string sub, string icon, bool active, bool isAlert, bool isGreen, Action act)[] toggles =
                    {
                        ("Wi-Fi", state.WifiEnabled ? "On" : "Off", "wifi", state.WifiEnabled, false, false, () => WindowsSystemHooks.SetWifiEnabled(state, !state.WifiEnabled)),
                        ("Bluetooth", state.BluetoothEnabled ? "On" : "Off", "bluetooth", state.BluetoothEnabled, false, false, () => WindowsSystemHooks.SetBluetoothEnabled(state, !state.BluetoothEnabled)),
                        ("Night light", state.NightLightEnabled ? "On" : "Off", "moon", state.NightLightEnabled, false, false, () => { state.NightLightEnabled = !state.NightLightEnabled; WindowsSystemHooks.SetNightLightEnabled(state.NightLightEnabled); }),
                        ("Focus", state.FocusModeEnabled ? "On" : "Off", "bell-off", state.FocusModeEnabled, false, false, () => WindowsSystemHooks.SetFocusModeEnabled(state, !state.FocusModeEnabled)),
                        ("Sound", state.MasterOutputMuted ? "Muted" : "On", state.MasterOutputMuted ? "volume-x" : "volume-2", state.MasterOutputMuted, state.MasterOutputMuted, false, () => WindowsSystemHooks.ToggleMasterOutputMute(state, showPopup: false)),
                        ("Mic", state.GlobalMicMuted ? "Muted" : "Live", state.GlobalMicMuted ? "mic-off" : "mic", !state.GlobalMicMuted, state.GlobalMicMuted, !state.GlobalMicMuted, () => WindowsSystemHooks.ToggleGlobalMicMute(state))
                    };

                    for (int i = 0; i < 6; ++i)
                    {
                        float bx = rightLeft + (i % 3) * (tileW + tileGap);
                        float by = bodyTop + (i / 3) * (tileH + tileGap);
                        var baseRect = new RectangleF(bx, by, tileW, tileH);
                        float tHov = EaseHover(state, $"c-t-{i}", r.IsHovered(baseRect, state.PointerDipX, state.PointerDipY));
                        bool act = toggles[i].active;
                        bool isAlert = toggles[i].isAlert;
                        bool isGreen = toggles[i].isGreen;
                        float onT = EaseHover(state, $"c-t-on-{i}", act || isAlert || isGreen);
                        var bRect = new RectangleF(bx, by - 1.4f * tHov, tileW, tileH);

                        Color offCard = Color.FromArgb((int)(24 + 20 * tHov), 255, 255, 255);
                        Color activeTargetCard = isAlert
                            ? Color.FromArgb((int)(222 + 20 * tHov), 74, 22, 24)
                            : (isGreen
                                ? Color.FromArgb((int)(224 + 20 * tHov), 18, 62, 34)
                                : Color.FromArgb((int)(228 + 20 * tHov), 19, 45, 73));
                        Color offCircle = Color.FromArgb((int)(38 + 20 * tHov), 255, 255, 255);
                        Color activeTargetCircle = isAlert
                            ? Color.FromArgb(255, 255, 69, 58)
                            : (isGreen
                                ? Color.FromArgb(255, 48, 209, 88)
                                : Color.FromArgb(255, 10, 132, 255));
                        Color cardCol = LerpCol(offCard, activeTargetCard, onT);
                        Color circleCol = LerpCol(offCircle, activeTargetCircle, onT);
                        Color iconCol = LerpCol(theme.TextPrimary, Color.White, onT);

                        r.FillRoundedRect(bRect, 15.0f, cardCol);
                        r.FillCircle(bRect.X + 20.0f, bRect.Y + 20.0f, 12.5f, circleCol);
                        r.DrawLucideIcon(toggles[i].icon, bRect.X + 20.0f, bRect.Y + 20.0f, 13.5f, iconCol, 1.7f);
                        r.DrawTextStr(toggles[i].label, new RectangleF(bRect.X + 10.0f, bRect.Y + 37.0f, tileW - 16.0f, 17.0f), 11.8f, true, theme.TextPrimary);
                        r.DrawTextStr(toggles[i].sub, new RectangleF(bRect.X + 10.0f, bRect.Y + 53.0f, tileW - 16.0f, 15.0f), 10.6f, false, theme.TextMuted);
                        r.AddHitRegion($"c-t-{i}", baseRect, toggles[i].act);
                    }

                    // Bottom: 3-segment power mode pill + Easy Snap + Per-App Volume Mixer buttons
                    float pwrY = bodyTop + pillH + 12.0f;
                    float mixerBtnW = MeasureButtonWidth(r, state, "Mixer", 10.6f, true, 28.0f, 68.0f, 96.0f);
                    float snapBtnW = MeasureButtonWidth(r, state, "Snap", 10.6f, true, 28.0f, 66.0f, 92.0f);
                    float pwrW = bodyW - mixerBtnW - snapBtnW - 14.0f;
                    var pwrTrack = new RectangleF(bodyLeft, pwrY, pwrW, 34.0f);
                    r.FillRoundedRect(pwrTrack, 17, Color.FromArgb(22, 255, 255, 255));
                    string[] pwrModes = { "Battery", "Balanced", "Perf" };
                    float segW = (pwrW - 6.0f) / 3.0f;
                    for (int p = 0; p < 3; ++p)
                    {
                        var segRect = new RectangleF(bodyLeft + 3.0f + p * segW, pwrY + 3.0f, segW, 28.0f);
                        bool pAct = (state.PowerModeIndex % 3) == p;
                        if (pAct) r.FillRoundedRect(segRect, 14, theme.Accent);
                        r.DrawTextStr(pwrModes[p], segRect, 10.8f, true,
                            pAct ? ThemeSpec.AdaptiveInkForBackground(theme.Accent) : theme.TextMuted, hAlign: StringAlignment.Center);
                        int capP = p;
                        r.AddHitRegion($"c-pwr-{p}", segRect, () => WindowsSystemHooks.SetPowerMode(state, capP));
                    }

                    var snapBtn = new RectangleF(bodyLeft + pwrW + 7.0f, pwrY, snapBtnW, 34.0f);
                    float sHov = EaseHover(state, "c-snap-open", r.IsHovered(snapBtn, state.PointerDipX, state.PointerDipY));
                    r.FillRoundedRect(snapBtn, 17.0f, s.EasySnapEnabled
                        ? Color.FromArgb((int)(56 + 26 * sHov), theme.Accent.R, theme.Accent.G, theme.Accent.B)
                        : Color.FromArgb((int)(24 + 22 * sHov), 255, 255, 255));
                    r.DrawTextStr("Snap", snapBtn, 10.6f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                    r.AddHitRegion("c-snap-open", snapBtn, () =>
                    {
                        state.ShowControlsEasySnap = true;
                        WindowsSystemHooks.RequestUiWake();
                    });

                    var mixerBtn = new RectangleF(snapBtn.Right + 7.0f, pwrY, mixerBtnW, 34.0f);
                    float mHov = EaseHover(state, "c-mix-open", r.IsHovered(mixerBtn, state.PointerDipX, state.PointerDipY));
                    r.FillRoundedRect(mixerBtn, 17.0f, Color.FromArgb((int)(28 + 22 * mHov), 255, 255, 255));
                    r.DrawTextStr("Mixer", mixerBtn, 10.6f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                    r.AddHitRegion("c-mix-open", mixerBtn, () =>
                    {
                        state.ShowControlsMixer = true;
                        WindowsSystemHooks.RefreshAppAudioSessions(state, force: true);
                        WindowsSystemHooks.RequestUiWake();
                    });
                    break;
                }

                case PanelId.Launcher:
                {
                    // Tools Tab (6-Square-Dots): Screenshot / Snip / Record launcher, 6 quick-tool slots, + recent captures
                    string[] capLabels = { "Screenshot", "Snip", state.IsRecordingScreen ? "Stop Rec" : "Record" };
                    string[] capIcons = { "camera", "scissors", "" };
                    float capGap = 10.0f;
                    float capW = (bodyW - capGap * 2.0f) / 3.0f;
                    for (int i = 0; i < 3; ++i)
                    {
                        float bx = bodyLeft + i * (capW + capGap);
                        var bRect = new RectangleF(bx, bodyTop, capW, 42.0f);
                        float bHov = EaseHover(state, $"l-cap-h-{i}", r.IsHovered(bRect, state.PointerDipX, state.PointerDipY));
                        r.FillRoundedRect(bRect, 14.0f, Color.FromArgb((int)(28 + 18 * bHov), 255, 255, 255));
                        if (i == 2)
                        {
                            r.FillCircle(bx + 28.0f, bRect.Y + 21.0f, 5.5f, Color.FromArgb(255, 255, 69, 58));
                            r.DrawTextStr(capLabels[i], new RectangleF(bx + 42.0f, bRect.Y, capW - 48.0f, bRect.Height), 13.0f, true, theme.TextPrimary);
                        }
                        else
                        {
                            float ix = bx + 26.0f;
                            r.DrawLucideIcon(capIcons[i], ix, bRect.Y + 21.0f, 16.5f, theme.TextPrimary);
                            r.DrawTextStr(capLabels[i], new RectangleF(ix + 14.0f, bRect.Y, capW - 44.0f, bRect.Height), 13.0f, true, theme.TextPrimary);
                        }
                        int capI = i;
                        r.AddHitRegion($"l-cap-{i}", bRect, () =>
                        {
                            if (capI == 0)
                            {
                                state.IslandOpen = false;
                                WindowsSystemHooks.CaptureFullScreenshot(state);
                            }
                            else if (capI == 1)
                            {
                                state.IslandOpen = false;
                                try { Process.Start(new ProcessStartInfo("ms-screenclip:") { UseShellExecute = true }); }
                                catch { WindowsSystemHooks.LaunchRegionSnip(state); }
                            }
                            else
                            {
                                state.IslandOpen = false;
                                if (state.IsRecordingScreen)
                                    WindowsSystemHooks.StopScreenRecording(state);
                                else
                                    WindowsSystemHooks.StartScreenRecording(state);
                            }
                        });
                    }

                    // 6 customizable quick-tool slots
                    float slotGap = 8.0f;
                    float slotW = (bodyW - slotGap * 5.0f) / 6.0f;
                    float slotY = bodyTop + 50.0f;
                    for (int i = 0; i < 6; ++i)
                    {
                        float sx = bodyLeft + i * (slotW + slotGap);
                        var sRect = new RectangleF(sx, slotY, slotW, 50.0f);
                        var slot = state.LauncherSlots[i];
                        bool configured = slot != null && !string.IsNullOrEmpty(slot.TargetPath);
                        float sHov = EaseHover(state, $"l-slot-h-{i}", r.IsHovered(sRect, state.PointerDipX, state.PointerDipY));
                        if (configured)
                        {
                            r.FillRoundedRect(sRect, 13.0f, Color.FromArgb((int)(22 + 18 * sHov), slot.BadgeColor.R, slot.BadgeColor.G, slot.BadgeColor.B));
                            Bitmap appIco = AppIcons.ForShortcut(slot.TargetPath);
                            if (appIco != null)
                            {
                                r.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                try { r.G.DrawImage(appIco, sx + (slotW - 26.0f) * 0.5f, slotY + 12.0f, 26.0f, 26.0f); } catch { }
                            }
                            else
                            {
                                r.FillCircle(sx + slotW * 0.5f, slotY + 25.0f, 12.0f, slot.BadgeColor);
                                r.DrawTextStr((i + 1).ToString(), sRect, 12.0f, true, Color.White, mono: true, hAlign: StringAlignment.Center);
                            }
                            r.DrawTextStr(EndEllipsis(slot.Label, 10), new RectangleF(sx - 2.0f, slotY + 52.0f, slotW + 4.0f, 18.0f), 11.0f, false, theme.TextMuted, hAlign: StringAlignment.Center);
                        }
                        else
                        {
                            using var dash = new Pen(Color.FromArgb((int)(78 + 44 * sHov), theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.3f);
                            dash.DashStyle = DashStyle.Custom;
                            dash.DashPattern = new[] { 3.5f, 3.5f };
                            using var sp = RoundedRectPath(sRect, 13.0f);
                            r.G.DrawPath(dash, sp);
                            r.DrawLucideIcon("plus", sx + slotW * 0.5f, slotY + 25.0f, 14.5f, theme.TextMuted);
                            r.DrawTextStr("Add", new RectangleF(sx - 2.0f, slotY + 52.0f, slotW + 4.0f, 18.0f), 11.2f, false,
                                Color.FromArgb(215, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), hAlign: StringAlignment.Center);
                        }
                        int slotIdx = i;
                        r.AddHitRegion($"l-slot-{i}", sRect, () => WindowsSystemHooks.ConfigureLauncherSlot(state, slotIdx));
                    }

                    // Recent captured screenshots strip
                    var captures = GetRecentCapturesCached();
                    float stripY = slotY + 76.0f;
                    if (captures.Count > 0)
                    {
                        r.DrawTextStr("Recent captures", new RectangleF(bodyLeft, stripY, 120.0f, 18.0f), 10.8f, true, theme.TextMuted);
                        int maxCaps = Math.Min(3, captures.Count);
                        float capTileW = (bodyW - 120.0f - (maxCaps - 1) * 6.0f) / maxCaps;
                        for (int ci = 0; ci < maxCaps; ++ci)
                        {
                            string path = captures[ci];
                            var cRect = new RectangleF(bodyLeft + 116.0f + ci * (capTileW + 6.0f), stripY - 2.0f, capTileW, 24.0f);
                            float cHov = EaseHover(state, $"l-shot-{ci}", r.IsHovered(cRect, state.PointerDipX, state.PointerDipY));
                            r.FillRoundedRect(cRect, 8.0f, Color.FromArgb((int)(22 + 20 * cHov), 255, 255, 255));
                            r.DrawLucideIcon("image", cRect.X + 12.0f, cRect.Y + 12.0f, 11.5f, theme.Accent);
                            r.DrawTextStr(EndEllipsis(Path.GetFileName(path), 12), new RectangleF(cRect.X + 22.0f, cRect.Y, cRect.Width - 26.0f, 24.0f), 10.4f, false, theme.TextPrimary);
                            string capPath = path;
                            r.AddHitRegion($"l-shot-{ci}", cRect, () =>
                            {
                                try { Process.Start(new ProcessStartInfo(capPath) { UseShellExecute = true }); } catch { }
                            });
                        }
                    }
                    break;
                }

                case PanelId.PhoneDeck:
                {
                    // Dedicated Phone Deck tab directly inside the notch (Off vs. Turned-On active state)
                    if (!s.PcDeckEnabled)
                    {
                        // OFF STATE: Clean hero prompt with "Turn on" and "Get the app"
                        r.DrawLucideIcon("smartphone", bodyLeft + 22.0f, bodyTop + 26.0f, 28.0f, theme.TextPrimary, 1.7f);
                        r.DrawTextStr("Your phone, as a deck for this PC",
                            new RectangleF(bodyLeft + 52.0f, bodyTop + 6.0f, bodyW - 52.0f, 24.0f), 15.0f, true, theme.TextPrimary);
                        r.DrawTextStr("A trackpad, music, apps, and modes for games and slides.",
                            new RectangleF(bodyLeft + 52.0f, bodyTop + 32.0f, bodyW - 52.0f, 20.0f), 12.0f, false, theme.TextMuted);
                        r.DrawTextStr("Off until you turn it on. Allow each phone directly here.",
                            new RectangleF(bodyLeft + 52.0f, bodyTop + 54.0f, bodyW - 52.0f, 20.0f), 11.6f, false, theme.TextFaint);

                        float btnY = bodyTop + 98.0f;
                        var turnOnBtn = new RectangleF(bodyLeft + 52.0f, btnY, 116.0f, 34.0f);
                        float onHov = EaseHover(state, "deck-on", r.IsHovered(turnOnBtn, state.PointerDipX, state.PointerDipY));
                        r.FillRoundedRect(turnOnBtn, 17.0f, Color.FromArgb(255, (int)(240 + 15 * onHov), (int)(240 + 15 * onHov), (int)(244 + 11 * onHov)));
                        r.DrawTextStr("\u23FB  " + Localization.T("Turn on"), turnOnBtn, 12.2f, true, Color.FromArgb(255, 14, 14, 16), hAlign: StringAlignment.Center);
                        r.AddHitRegion("deck-toggle", turnOnBtn, () =>
                        {
                            if (LocalNetworkServers.DetectPrivateNetworkAndLocalIp(state))
                            {
                                s.PcDeckEnabled = true;
                                LocalNetworkServers.GenerateTwoMinutePairingCode(state);
                                LocalNetworkServers.ApplyDeckEnabled(state);
                                ConfigManager.SaveAtomic(state);
                            }
                        });

                        var getAppBtn = new RectangleF(turnOnBtn.Right + 12.0f, btnY, 134.0f, 34.0f);
                        float appHov = EaseHover(state, "deck-app", r.IsHovered(getAppBtn, state.PointerDipX, state.PointerDipY));
                        r.FillRoundedRect(getAppBtn, 17.0f, Color.FromArgb((int)(28 + 20 * appHov), 255, 255, 255));
                        r.DrawLucideIcon("smartphone", getAppBtn.X + 18.0f, getAppBtn.Y + 17.0f, 14.0f, theme.TextPrimary);
                        r.DrawTextStr("Get the app", new RectangleF(getAppBtn.X + 30.0f, getAppBtn.Y, getAppBtn.Width - 36.0f, getAppBtn.Height), 12.2f, true, theme.TextPrimary);
                        r.AddHitRegion("deck-getapp", getAppBtn, () =>
                        {
                            PhoneTransferQrWindow.ShowFor(state, mode: PhoneQrMode.PairPc, startOnAppDownload: true);
                        });
                    }
                    else
                    {
                        // TURNED-ON STATE: Active Phone Deck dashboard right inside the notch
                        long nowTickMs = ConfigManager.GetTickMs();
                        var liveDevices = new List<PairedDeckDevice>();
                        if (state.PairedDeckDevices != null)
                        {
                            foreach (var dev in state.PairedDeckDevices)
                            {
                                if (dev != null && LocalNetworkServers.IsPhoneLive(state, dev))
                                    liveDevices.Add(dev);
                            }
                        }
                        int liveCount = liveDevices.Count;
                        bool hasLive = liveCount > 0;

                        // Header bar: green "Live" ONLY when a phone is actively connected; otherwise muted "Ready"
                        r.FillCircle(bodyLeft + 8.0f, bodyTop + 12.0f, 4.5f,
                            hasLive ? Color.FromArgb(255, 48, 209, 88) : Color.FromArgb(255, 255, 190, 40));
                        r.DrawTextStr(hasLive ? "Phone Deck \u00B7 Live" : "Phone Deck \u00B7 Waiting",
                            new RectangleF(bodyLeft + 18.0f, bodyTop, 162.0f, 24.0f), 14.0f, true, theme.TextPrimary);
                        r.DrawTextStr($"{state.LocalPrivateIp}:{s.PcDeckTlsPort}",
                            new RectangleF(bodyLeft + 182.0f, bodyTop + 2.0f, 124.0f, 20.0f), 11.0f, false, theme.TextMuted, mono: true);

                        var turnOffBtn = new RectangleF(bodyLeft + bodyW - 88.0f, bodyTop - 1.0f, 88.0f, 26.0f);
                        float offHov = EaseHover(state, "deck-off", r.IsHovered(turnOffBtn, state.PointerDipX, state.PointerDipY));
                        r.FillRoundedRect(turnOffBtn, 13.0f, Color.FromArgb((int)(28 + 20 * offHov), 255, 69, 58));
                        r.DrawTextStr("Turn off", turnOffBtn, 11.2f, true, Color.FromArgb(255, 255, 110, 100), hAlign: StringAlignment.Center);
                        r.AddHitRegion("deck-toggle", turnOffBtn, () =>
                        {
                            s.PcDeckEnabled = false;
                            LocalNetworkServers.ApplyDeckEnabled(state);
                            ConfigManager.SaveAtomic(state);
                        });

                        // Left card: Pairing Code + Link Phone QR quick launch
                        float cardY = bodyTop + 34.0f;
                        float cardH = 88.0f;
                        var pairCard = new RectangleF(bodyLeft, cardY, 196.0f, cardH);
                        r.FillRoundedRect(pairCard, 14.0f, Color.FromArgb(22, 255, 255, 255));
                        r.DrawTextStr("PAIRING CODE", new RectangleF(pairCard.X + 12.0f, pairCard.Y + 8.0f, 110.0f, 15.0f), 9.8f, true, theme.TextFaint, mono: true);
                        string code = string.IsNullOrWhiteSpace(state.ActivePairingCode) ? "------" : state.ActivePairingCode;
                        r.DrawTextStr(code, new RectangleF(pairCard.X + 12.0f, pairCard.Y + 25.0f, 114.0f, 28.0f), 18.0f, true, theme.Accent, mono: true);

                        var qrBtn = new RectangleF(pairCard.X + 12.0f, pairCard.Bottom - 28.0f, 84.0f, 22.0f);
                        r.FillRoundedRect(qrBtn, 11.0f, Color.FromArgb(46, theme.Accent.R, theme.Accent.G, theme.Accent.B));
                        r.DrawTextStr("Link", qrBtn, 10.6f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.AddHitRegion("deck-qr", qrBtn, () =>
                        {
                            if (string.IsNullOrWhiteSpace(state.ActivePairingCode) || ConfigManager.GetTickMs() > state.PairingCodeExpireMs)
                                LocalNetworkServers.GenerateTwoMinutePairingCode(state);
                            PhoneTransferQrWindow.ShowFor(state, mode: PhoneQrMode.PairPc);
                        });

                        var newCodeBtn = new RectangleF(qrBtn.Right + 8.0f, pairCard.Bottom - 28.0f, 80.0f, 22.0f);
                        r.FillRoundedRect(newCodeBtn, 11.0f, Color.FromArgb(22, 255, 255, 255));
                        r.DrawTextStr("Refresh", newCodeBtn, 10.6f, false, theme.TextMuted, hAlign: StringAlignment.Center);
                        r.AddHitRegion("deck-newcode", newCodeBtn, () => LocalNetworkServers.GenerateTwoMinutePairingCode(state));

                        // Right card: Strictly CONNECTED phones right now (never stale offline phones)
                        var phonesCard = new RectangleF(pairCard.Right + 10.0f, cardY, bodyW - pairCard.Width - 10.0f, cardH);
                        r.FillRoundedRect(phonesCard, 14.0f, Color.FromArgb(22, 255, 255, 255));
                        r.DrawTextStr(hasLive ? $"CONNECTED ({liveCount})" : "CONNECTED PHONES",
                            new RectangleF(phonesCard.X + 12.0f, phonesCard.Y + 8.0f, phonesCard.Width - 24.0f, 15.0f), 9.8f, true, theme.TextFaint, mono: true);
                        if (!hasLive)
                        {
                            r.DrawTextStr("No phone connected", new RectangleF(phonesCard.X + 12.0f, phonesCard.Y + 30.0f, phonesCard.Width - 24.0f, 20.0f), 12.2f, true, theme.TextPrimary);
                            r.DrawTextStr("Open OpenPixel Deck on your phone or click Show QR to link.", new RectangleF(phonesCard.X + 12.0f, phonesCard.Y + 50.0f, phonesCard.Width - 24.0f, 30.0f), 10.4f, false, theme.TextMuted, noWrap: false);
                        }
                        else
                        {
                            int showP = Math.Min(2, liveCount);
                            for (int pi = 0; pi < showP; ++pi)
                            {
                                var dev = liveDevices[pi];
                                float py = phonesCard.Y + 28.0f + pi * 28.0f;
                                r.FillCircle(phonesCard.X + 18.0f, py + 11.0f, 3.5f, Color.FromArgb(255, 48, 209, 88));
                                string devLabel = string.IsNullOrWhiteSpace(dev.DeviceName) ? dev.Model : dev.DeviceName;
                                r.DrawTextStr(string.IsNullOrWhiteSpace(devLabel) ? "Android Phone" : devLabel,
                                    new RectangleF(phonesCard.X + 28.0f, py, phonesCard.Width - 88.0f, 22.0f), 11.8f, true, theme.TextPrimary);
                                r.DrawTextStr(dev.IpAddress ?? "LAN", new RectangleF(phonesCard.Right - 64.0f, py, 52.0f, 22.0f), 10.2f, false, theme.TextMuted, mono: true, hAlign: StringAlignment.Far);
                            }
                        }

                        // Bottom Deck Modes strip (Music, Trackpad, Apps, Volume, PC)
                        string[] deckModes = { "Music", "Trackpad", "Apps", "Volume", "PC" };
                        float modeY = cardY + cardH + 10.0f;
                        float modeGap = 6.0f;
                        float modeW = (bodyW - modeGap * (deckModes.Length - 1)) / deckModes.Length;
                        for (int m = 0; m < deckModes.Length; ++m)
                        {
                            var mRect = new RectangleF(bodyLeft + m * (modeW + modeGap), modeY, modeW, 28.0f);
                            int capturedM = m;
                            float mHov = EaseHover(state, $"deck-mode-{m}", r.IsHovered(mRect, state.PointerDipX, state.PointerDipY));
                            bool mAct = m == 0;
                            r.FillRoundedRect(mRect, 14.0f, mAct
                                ? Color.FromArgb((int)(42 + 22 * mHov), theme.Accent.R, theme.Accent.G, theme.Accent.B)
                                : Color.FromArgb((int)(18 + 20 * mHov), 255, 255, 255));
                            r.DrawTextStr(deckModes[m], mRect, 11.2f, mAct, mAct || mHov > 0.25f ? theme.TextPrimary : theme.TextMuted, hAlign: StringAlignment.Center);
                            r.AddHitRegion($"deck-mode-{m}", mRect, () =>
                            {
                                switch (capturedM)
                                {
                                    case 0: state.ActivePanel = PanelId.Music; break;
                                    case 1:
                                    {
                                        // Open the local web deck (trackpad/remote) in browser
                                        string ip = string.IsNullOrWhiteSpace(state.LocalPrivateIp) ? "127.0.0.1" : state.LocalPrivateIp;
                                        string url = $"http://{ip}:{s.PcDeckPort}/";
                                        _ = System.Threading.Tasks.Task.Run(() =>
                                        {
                                            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
                                        });
                                        break;
                                    }
                                    case 2: state.ActivePanel = PanelId.Launcher; break;
                                    case 3: state.ActivePanel = PanelId.Controls; break;
                                    case 4:
                                    {
                                        // Open PC power/system controls panel inside the notch
                                        state.ActivePanel = PanelId.Controls;
                                        break;
                                    }
                                }
                                WindowsSystemHooks.RequestUiWake();
                            });
                        }
                    }
                    break;
                }

                case PanelId.Calls:
                {
                    // Live volume-reactive Calls panel with elapsed timer + active mic app underneath
                    float micCx = bodyLeft + 68.0f;
                    float micCy = bodyTop + 56.0f;
                    bool muted = state.GlobalMicMuted;
                    float micLevel = muted ? 0.0f : Math.Clamp(MathF.Pow(state.MicPeakSmoothed * 2.2f, 0.72f), 0.0f, 1.0f);
                    Color dimGreen = Color.FromArgb(255, 28, 108, 56);
                    Color brightGreen = Color.FromArgb(255, 118, 255, 156);
                    Color live = muted ? Color.FromArgb(255, 255, 69, 58) : LerpCol(dimGreen, brightGreen, micLevel);

                    if (!muted)
                    {
                        r.FillCircle(micCx, micCy, 42.0f + 7.0f * micLevel, Color.FromArgb((int)(18 + 54 * micLevel), live.R, live.G, live.B));
                    }
                    r.FillCircle(micCx, micCy, 39.0f, muted ? Color.FromArgb(52, 255, 69, 58) : Color.FromArgb((int)(28 + 46 * micLevel), live.R, live.G, live.B));
                    r.DrawCircle(micCx, micCy, 39.0f, Color.FromArgb(muted ? 210 : (int)(110 + 135 * micLevel), live.R, live.G, live.B), 1.8f);
                    r.DrawLucideIcon("mic", micCx, micCy, 26.0f, muted ? live : LerpCol(theme.TextPrimary, brightGreen, micLevel * 0.7f), 1.9f);

                    string micTimer = state.Sensors.MicCallStartMs > 0
                        ? FormatTimeSec(Math.Max(0.0, (ConfigManager.GetTickMs() - state.Sensors.MicCallStartMs) / 1000.0))
                        : "0:00";
                    string micContext = muted
                        ? "Mic muted"
                        : (!string.IsNullOrWhiteSpace(state.Sensors.MicAppName) ? state.Sensors.MicAppName : (state.Sensors.MicActive ? "Voice call" : "Click to mute"));
                    r.DrawTextStr(state.Sensors.MicActive || state.Sensors.MicCallStartMs > 0 ? micTimer : (muted ? "Muted" : "Hearing you"),
                        new RectangleF(micCx - 66.0f, bodyTop + 102.0f, 132.0f, 20.0f), 13.0f, true, muted ? live : theme.TextPrimary, mono: state.Sensors.MicActive, hAlign: StringAlignment.Center);
                    r.DrawTextStr(micContext, new RectangleF(micCx - 66.0f, bodyTop + 122.0f, 132.0f, 18.0f), 11.2f, false, theme.TextMuted, hAlign: StringAlignment.Center);
                    r.AddHitRegion("calls-mic", new RectangleF(micCx - 44.0f, micCy - 44.0f, 88.0f, 88.0f), () => WindowsSystemHooks.ToggleGlobalMicMute(state));

                    float rx = bodyLeft + 148.0f;
                    float rw = bodyW - 148.0f;
                    r.DrawTextStr(state.Sensors.MicActive ? $"Active in {micContext}" : "Ready for calls",
                        new RectangleF(rx, bodyTop + 2.0f, rw, 24.0f), 14.5f, true, theme.TextPrimary);
                    r.DrawTextStr("Live microphone level & audio device checks.",
                        new RectangleF(rx, bodyTop + 26.0f, rw, 18.0f), 11.4f, false, theme.TextMuted);

                    void DeviceRow(string id, float y, string icon, string label, float meter01, Action test)
                    {
                        var row = new RectangleF(rx, bodyTop + y, rw, 34.0f);
                        r.FillRoundedRect(row, 15.0f, Color.FromArgb(24, 255, 255, 255));
                        if (meter01 > 0.02f)
                        {
                            float mw = Math.Max(8.0f, (row.Width - 62.0f) * meter01);
                            r.FillRoundedRect(new RectangleF(row.X + 4.0f, row.Bottom - 4.5f, mw, 2.5f), 1.2f, live);
                        }
                        r.DrawLucideIcon(icon, row.X + 18.0f, row.Y + 17.0f, 14.5f, theme.TextMuted);
                        r.DrawTextStr(label, new RectangleF(row.X + 34.0f, row.Y, rw - 98.0f, row.Height), 11.8f, false, theme.TextPrimary);
                        var testBtn = new RectangleF(row.Right - 52.0f, row.Y + 5.0f, 46.0f, 24.0f);
                        r.FillRoundedRect(testBtn, 12.0f, Color.FromArgb(28, 255, 255, 255));
                        r.DrawTextStr("Test", testBtn, 11.0f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.AddHitRegion(id + "-test", testBtn, test);
                        r.AddHitRegion(id, new RectangleF(row.X, row.Y, rw - 56.0f, row.Height), test);
                    }
                    DeviceRow("calls-spk", 52.0f, "headphones", "Speakers (Default)", 0.0f, () => System.Media.SystemSounds.Asterisk.Play());
                    DeviceRow("calls-mic-src", 92.0f, "mic", "Microphone (Live Level)", micLevel, () => System.Media.SystemSounds.Asterisk.Play());

                    var camBtn = new RectangleF(rx, bodyTop + 134.0f, 134.0f, 30.0f);
                    r.FillRoundedRect(camBtn, 15.0f, Color.FromArgb(28, 255, 255, 255));
                    r.DrawLucideIcon("camera", camBtn.X + 18.0f, camBtn.Y + 15.0f, 14.5f, theme.TextPrimary);
                    r.DrawTextStr("Check camera", new RectangleF(camBtn.X + 32.0f, camBtn.Y, 96.0f, camBtn.Height), 11.4f, true, theme.TextPrimary);
                    r.AddHitRegion("calls-cam", camBtn, () => { try { Process.Start(new ProcessStartInfo("microsoft.windows.camera:") { UseShellExecute = true }); } catch { } });
                    break;
                }
                case PanelId.Terminal:
                    RenderTerminalPanel(r, state, bodyLeft, bodyTop, bodyW, theme, timeSec);
                    break;
                case PanelId.GitHub:
                    RenderGitHubPanel(r, state, bodyLeft, bodyTop, bodyW, theme, timeSec);
                    break;
                case PanelId.AiChat:
                    RenderAiChatPanel(r, state, bodyLeft, bodyTop, bodyW, theme, timeSec);
                    break;
                case PanelId.AiUsage:
                    RenderAiUsagePanel(r, state, bodyLeft, bodyTop, bodyW, theme, timeSec);
                    break;
                case PanelId.Discord:
                    RenderDiscordPanel(r, state, bodyLeft, bodyTop, bodyW, theme, timeSec);
                    break;
                case PanelId.Files:
                    RenderFilesPanel(r, state, bodyLeft, bodyTop, bodyW, theme, timeSec);
                    break;
                case PanelId.Wallpapers:
                    RenderWallpapersPanel(r, state, bodyLeft, bodyTop, bodyW, theme, timeSec);
                    break;
                case PanelId.Memory:
                    RenderMemoryOptimizerPanel(r, state, bodyLeft, bodyTop, bodyW, height, theme);
                    break;
            }
        }

        private static void RenderMemoryOptimizerPanel(
            LiquidGlassRenderer r, GlobalAppState state,
            float bodyLeft, float bodyTop, float bodyW, float cardH, ThemeSpec theme)
        {
            var snap = MemoryOptimizerService.GetSnapshot(refreshTopApps: true);
            var s = state.Settings;

            float leftW = Math.Min(212.0f, bodyW * 0.46f);
            float rightX = bodyLeft + leftW + 12.0f;
            float rightW = Math.Max(140.0f, bodyW - leftW - 12.0f);

            // ── Left column: Circular RAM Gauge + Stats + Action Buttons ──
            Color ringCol = snap.LoadPercent >= 82
                ? Color.FromArgb(255, 255, 82, 74)
                : (snap.LoadPercent >= 65 ? Color.FromArgb(255, 255, 184, 56) : Color.FromArgb(255, 52, 211, 122));

            float gaugeSize = 76.0f;
            var gaugeRect = new RectangleF(bodyLeft + 2.0f, bodyTop + 6.0f, gaugeSize, gaugeSize);
            using (var bgPen = new Pen(Color.FromArgb(34, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 7.0f))
            {
                r.G.DrawArc(bgPen, gaugeRect, 0, 360);
            }
            float sweep = Math.Clamp(snap.LoadPercent, 2, 100) * 3.6f;
            using (var fgPen = new Pen(ringCol, 7.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                r.G.DrawArc(fgPen, gaugeRect, -90.0f, sweep);
            }
            r.DrawTextStr($"{snap.LoadPercent}%", new RectangleF(gaugeRect.X, gaugeRect.Y + 21.0f, gaugeRect.Width, 22.0f), 14.5f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
            r.DrawTextStr("RAM", new RectangleF(gaugeRect.X, gaugeRect.Y + 42.0f, gaugeRect.Width, 14.0f), 7.8f, true, theme.TextMuted, hAlign: StringAlignment.Center);

            // Readout next to gauge
            float statX = gaugeRect.Right + 12.0f;
            float statW = Math.Max(70.0f, leftW - gaugeSize - 14.0f);
            r.DrawTextStr("Memory", new RectangleF(statX, bodyTop + 6.0f, statW, 18.0f), 10.6f, true, theme.TextPrimary);
            string usedStr = $"{MemoryOptimizerService.FormatBytes(snap.UsedBytes)}";
            string totStr = $"{MemoryOptimizerService.FormatBytes(snap.TotalBytes)}";
            r.DrawTextStr($"{usedStr} / {totStr}", new RectangleF(statX, bodyTop + 25.0f, statW + 14.0f, 16.0f), 8.6f, false, theme.TextMuted, mono: true);
            r.DrawTextStr(MemoryOptimizerService.FormatBytes(snap.AvailableBytes) + " " + Localization.T("free"),
                new RectangleF(statX, bodyTop + 42.0f, statW, 15.0f), 8.4f, true, ringCol);

            string statusLine = !string.IsNullOrEmpty(snap.StatusText)
                ? snap.StatusText
                : (snap.SessionFreedBytes > 0 ? $"Session: {MemoryOptimizerService.FormatBytes(snap.SessionFreedBytes)}" : "Ready to optimize");
            r.DrawTextStr(statusLine, new RectangleF(statX, bodyTop + 60.0f, statW, 16.0f), 8.0f, false,
                snap.LastFreedBytes > 0 ? Color.FromArgb(255, 72, 224, 138) : theme.TextFaint);

            // Primary "Clean RAM" button + "Deep" button
            float btnY = bodyTop + 96.0f;
            float cleanW = leftW * 0.56f;
            var cleanBtn = new RectangleF(bodyLeft, btnY, cleanW, 32.0f);
            float cleanHov = EaseHover(state, "mem-clean", r.IsHovered(cleanBtn, state.PointerDipX, state.PointerDipY));
            Color cleanBg = snap.IsCleaning
                ? Color.FromArgb(120, theme.Accent.R, theme.Accent.G, theme.Accent.B)
                : LerpCol(theme.Accent, Color.White, cleanHov * 0.18f);
            r.FillRoundedRect(cleanBtn, 10.0f, cleanBg);
            r.DrawTextStr(snap.IsCleaning ? "Cleaning..." : "Clean RAM", cleanBtn, 9.8f, true, ThemeSpec.AdaptiveInkForBackground(theme.Accent), hAlign: StringAlignment.Center);
            r.AddHitRegion("mem-clean", cleanBtn, () =>
            {
                MemoryOptimizerService.CleanAsync(MemoryCleanAreas.SmartDefault, protectForeground: true);
            });

            float deepX = cleanBtn.Right + 6.0f;
            float deepW = Math.Max(60.0f, leftW - cleanW - 6.0f);
            var deepBtn = new RectangleF(deepX, btnY, deepW, 32.0f);
            float deepHov = EaseHover(state, "mem-deep", r.IsHovered(deepBtn, state.PointerDipX, state.PointerDipY));
            r.FillRoundedRect(deepBtn, 10.0f, Color.FromArgb((int)(28 + 22 * deepHov), theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
            r.DrawRoundedRect(deepBtn, 10.0f, Color.FromArgb(52, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.0f);
            if (!snap.IsElevated)
            {
                r.DrawLucideIcon("shield", deepBtn.X + 16.0f, deepBtn.Y + deepBtn.Height * 0.5f, 11.5f, theme.Accent, 1.6f);
                r.DrawTextStr("Deep", new RectangleF(deepBtn.X + 24.0f, deepBtn.Y, deepBtn.Width - 26.0f, deepBtn.Height), 9.0f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
            }
            else
            {
                r.DrawTextStr("Deep", deepBtn, 9.0f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
            }
            r.AddHitRegion("mem-deep", deepBtn, () =>
            {
                MemoryOptimizerService.DeepCleanElevatedAsync();
            });

            // Auto-clean toggle row underneath buttons
            var autoBtn = new RectangleF(bodyLeft, btnY + 38.0f, leftW, 26.0f);
            float autoHov = EaseHover(state, "mem-auto", r.IsHovered(autoBtn, state.PointerDipX, state.PointerDipY));
            bool autoOn = s.MemoryAutoCleanEnabled;
            r.FillRoundedRect(autoBtn, 8.0f, autoOn
                ? Color.FromArgb(38, 52, 211, 122)
                : Color.FromArgb((int)(18 + 14 * autoHov), theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
            r.DrawRoundedRect(autoBtn, 8.0f, autoOn
                ? Color.FromArgb(110, 52, 211, 122)
                : Color.FromArgb(30, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.0f);
            r.DrawTextStr("Keep RAM low", new RectangleF(autoBtn.X + 10.0f, autoBtn.Y, autoBtn.Width - 48.0f, autoBtn.Height), 8.5f, true, theme.TextPrimary);
            float stateW = 32.0f + TranslatedExtra(r, state, autoOn ? "ON" : "OFF", 8.4f, true);
            r.DrawTextStr(autoOn ? "ON" : "OFF", new RectangleF(autoBtn.Right - stateW - 8.0f, autoBtn.Y, stateW, autoBtn.Height), 8.4f, true,
                autoOn ? Color.FromArgb(255, 72, 224, 138) : theme.TextMuted, hAlign: StringAlignment.Far);
            r.AddHitRegion("mem-auto", autoBtn, () =>
            {
                s.MemoryAutoCleanEnabled = !s.MemoryAutoCleanEnabled;
                ConfigManager.SaveAtomic(state);
            });

            // ── Right column: Top RAM-Hungry Apps with 1-Click Per-App Trim ──
            r.DrawTextStr("TOP MEMORY APPS", new RectangleF(rightX, bodyTop + 4.0f, rightW - 92.0f, 16.0f), 7.8f, true, theme.TextMuted);
            r.DrawTextStr("Active safe", new RectangleF(rightX + rightW - 92.0f, bodyTop + 4.0f, 92.0f, 16.0f), 7.6f, false, theme.TextFaint, hAlign: StringAlignment.Far);

            float rowY = bodyTop + 24.0f;
            float rowH = 38.0f;
            if (snap.TopApps.Count == 0)
            {
                r.DrawTextStr("Scanning running apps...", new RectangleF(rightX, rowY + 26.0f, rightW, 20.0f), 9.0f, false, theme.TextMuted, hAlign: StringAlignment.Center);
            }
            else
            {
                for (int i = 0; i < snap.TopApps.Count && i < 3; ++i)
                {
                    var app = snap.TopApps[i];
                    var rowRect = new RectangleF(rightX, rowY, rightW, rowH - 4.0f);
                    r.FillRoundedRect(rowRect, 9.0f, Color.FromArgb(22, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                    r.DrawRoundedRect(rowRect, 9.0f, Color.FromArgb(26, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.0f);

                    string label = app.ProcessCount > 1 ? $"{app.Name} ({app.ProcessCount})" : app.Name;
                    r.DrawTextStr(label, new RectangleF(rowRect.X + 10.0f, rowRect.Y + 3.0f, rowRect.Width - 68.0f, 16.0f), 9.2f, true, theme.TextPrimary);
                    r.DrawTextStr(MemoryOptimizerService.FormatBytes(app.Bytes), new RectangleF(rowRect.X + 10.0f, rowRect.Y + 18.0f, rowRect.Width - 68.0f, 14.0f), 8.2f, false, theme.TextMuted, mono: true);

                    // English sets the smallest width; a longer translated word grows the
                    // button to the left, inside the row it already owns.
                    float trimW = 40.0f + TranslatedExtra(r, state, "Trim", 8.2f, true);
                    var trimBtn = new RectangleF(rowRect.Right - trimW - 8.0f, rowRect.Y + 6.0f, trimW, 22.0f);
                    string trimKey = $"mem-trim-{i}";
                    float trimHov = EaseHover(state, trimKey, r.IsHovered(trimBtn, state.PointerDipX, state.PointerDipY));
                    r.FillRoundedRect(trimBtn, 7.0f, Color.FromArgb((int)(28 + 30 * trimHov), theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                    r.DrawTextStr("Trim", trimBtn, 8.2f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                    string capName = app.Name;
                    r.AddHitRegion(trimKey, trimBtn, () => MemoryOptimizerService.TrimAppAsync(capName));

                    rowY += rowH;
                }
            }

            // Subtle capability footer
            r.DrawTextStr("Working sets · standby · modified · cache",
                new RectangleF(rightX, bodyTop + 144.0f, rightW, 18.0f), 7.5f, false, theme.TextFaint, hAlign: StringAlignment.Center);

            // ── Bottom Section: Safe Storage Optimizer (Temp, Crash Logs & Shader Cache Only) ──
            float storTop = bodyTop + 162.0f;
            r.DrawLine(bodyLeft, storTop - 5.0f, bodyLeft + bodyW, storTop - 5.0f,
                Color.FromArgb(30, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.0f);

            var stor = StorageOptimizerService.GetSnapshot(autoScanIfStale: true);
            var storCard = new RectangleF(bodyLeft, storTop + 2.0f, bodyW, 72.0f);
            r.FillRoundedRect(storCard, 12.0f, Color.FromArgb(18, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
            r.DrawRoundedRect(storCard, 12.0f, Color.FromArgb(26, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.0f);

            float storBtnAreaW = 148.0f;
            float storInfoX = storCard.X + 12.0f;
            float storInfoW = Math.Max(140.0f, storCard.Width - storBtnAreaW - 22.0f);

            // Built from parts so every language translates its own words and the
            // numbers stay numbers.
            string driveFreeStr = stor.DriveTotalBytes > 0
                ? "  ·  " + MemoryOptimizerService.FormatBytes(stor.DriveFreeBytes) + " " + Localization.T("free")
                : "";
            r.DrawTextStr(Localization.T("Storage Optimizer") + driveFreeStr,
                new RectangleF(storInfoX, storCard.Y + 9.0f, storInfoW, 18.0f),
                9.8f, true, theme.TextPrimary);

            string storStatus;
            if (stor.IsScanning) storStatus = Localization.T("Scanning…");
            else if (stor.IsCleaning) storStatus = Localization.T("Cleaning…");
            else if (stor.LastFreedBytes > 0 && stor.LastDeletedFiles > 0)
                storStatus = Localization.T("Freed") + " " + MemoryOptimizerService.FormatBytes(stor.LastFreedBytes) +
                             " (" + stor.LastDeletedFiles.ToString("N0") + " " + Localization.T("temp files") + ")";
            else if (stor.LastFreedBytes > 0) storStatus = Localization.T("Already clean · No unused temp files");
            else if (stor.ReclaimableBytes > 0)
                storStatus = MemoryOptimizerService.FormatBytes(stor.ReclaimableBytes) + " " + Localization.T("reclaimable") +
                             " (" + stor.ReclaimableFiles.ToString("N0") + " " + Localization.T("files") + ")";
            else storStatus = Localization.T("Storage is clean");
            Color storStatusCol = stor.LastFreedBytes > 0 && !stor.IsScanning && !stor.IsCleaning
                ? Color.FromArgb(255, 72, 224, 138)
                : (stor.ReclaimableBytes > 100 * 1024 * 1024 ? Color.FromArgb(255, 255, 196, 68) : theme.TextMuted);
            r.DrawTextStr(storStatus, new RectangleF(storInfoX, storCard.Y + 29.0f, storInfoW, 16.0f),
                8.5f, true, storStatusCol);

            r.DrawTextStr("Temp, crash logs & shader cache only",
                new RectangleF(storInfoX, storCard.Y + 49.0f, storInfoW, 15.0f), 7.6f, false, theme.TextFaint);

            // Right-side Scan + Clean buttons
            float storBtnY = storCard.Y + 22.0f;
            var scanBtn = new RectangleF(storCard.Right - storBtnAreaW - 10.0f, storBtnY, 58.0f, 32.0f);
            float scanHov = EaseHover(state, "stor-scan", r.IsHovered(scanBtn, state.PointerDipX, state.PointerDipY));
            r.FillRoundedRect(scanBtn, 9.0f, Color.FromArgb((int)(26 + 22 * scanHov), theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
            r.DrawRoundedRect(scanBtn, 9.0f, Color.FromArgb(46, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.0f);
            r.DrawTextStr(stor.IsScanning ? "..." : "Scan", scanBtn, 8.8f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
            r.AddHitRegion("stor-scan", scanBtn, () => StorageOptimizerService.ScanAsync());

            var storCleanBtn = new RectangleF(scanBtn.Right + 6.0f, storBtnY, 84.0f, 32.0f);
            float scHov = EaseHover(state, "stor-clean", r.IsHovered(storCleanBtn, state.PointerDipX, state.PointerDipY));
            Color scBase = Color.FromArgb(255, 48, 209, 88);
            Color scBg = stor.IsCleaning
                ? Color.FromArgb(120, scBase.R, scBase.G, scBase.B)
                : LerpCol(scBase, Color.White, scHov * 0.16f);
            r.FillRoundedRect(storCleanBtn, 9.0f, scBg);
            r.DrawTextStr(stor.IsCleaning ? "Cleaning..." : "Clean Temp", storCleanBtn, 8.8f, true, Color.FromArgb(255, 10, 22, 14), hAlign: StringAlignment.Center);
            r.AddHitRegion("stor-clean", storCleanBtn, () => StorageOptimizerService.CleanAsync());
        }

        // The shelf's tiles are illustrations at 58x58: a photo with its horizon, a
        // video still with a play badge, a vinyl disc, and paper documents for
        // PDF/ZIP. Files that exist on disk still take their real shell icon above.
        // Maps a file extension to the demo's own captured tile art.
        private static string ShelfTileArt(string ext) => ext switch
        {
            "PNG" or "JPG" or "JPEG" or "GIF" or "WEBP" or "BMP" => "shelf-tile-1",
            "MP4" or "MOV" or "WEBM" or "MKV" or "AVI" => "shelf-tile-2",
            "MP3" or "WAV" or "M4A" or "FLAC" or "OGG" or "AAC" => "shelf-tile-3",
            "PDF" => "shelf-tile-4",
            "ZIP" or "RAR" or "7Z" or "TAR" or "GZ" => "shelf-tile-5",
            _ => ""
        };

        private static void DrawShelfThumb(LiquidGlassRenderer r, RectangleF tile, string ext)
        {
            Graphics g = r.G;
            switch (ext)
            {
                case "PNG": case "JPG": case "JPEG": case "GIF": case "WEBP": case "BMP":
                {
                    // Polaroid: paper margin around a sunset photo with its horizon.
                    r.FillRoundedRect(tile, 10.0f, Color.FromArgb(255, 242, 240, 236));
                    var photo = new RectangleF(tile.X + 4.0f, tile.Y + 4.0f, tile.Width - 8.0f, tile.Height - 13.0f);
                    using (var path = RoundedRectPath(photo, 5.0f))
                    {
                        using Region prev = g.Clip;
                        g.SetClip(path, CombineMode.Intersect);
                        // The demo's photo: a rose-to-amber sky, a cream sun half sunk at
                        // the horizon, a navy sea and short cream reflection lines.
                        using (var sky = new LinearGradientBrush(photo, Color.FromArgb(255, 206, 62, 138), Color.FromArgb(255, 255, 170, 74), 90f))
                        {
                            var blend = new System.Drawing.Drawing2D.ColorBlend(3)
                            {
                                Colors = new[] { Color.FromArgb(255, 188, 44, 138), Color.FromArgb(255, 247, 108, 108), Color.FromArgb(255, 255, 186, 92) },
                                Positions = new[] { 0.0f, 0.55f, 1.0f }
                            };
                            sky.InterpolationColors = blend;
                            g.FillRectangle(sky, photo);
                        }
                        float horizon = photo.Bottom - 11.0f;
                        using (var sea = new SolidBrush(Color.FromArgb(255, 24, 34, 84)))
                            g.FillRectangle(sea, photo.X, horizon, photo.Width, photo.Bottom - horizon);
                        r.FillCircle(photo.X + photo.Width * 0.5f, horizon, 7.4f, Color.FromArgb(255, 255, 226, 158));
                        using (var glint = new SolidBrush(Color.FromArgb(190, 255, 214, 160)))
                        {
                            g.FillRectangle(glint, photo.X + photo.Width * 0.5f - 8.0f, horizon + 2.5f, 16.0f, 1.2f);
                            g.FillRectangle(glint, photo.X + photo.Width * 0.5f - 5.0f, horizon + 5.5f, 10.0f, 1.0f);
                        }
                        g.Clip = prev;
                    }
                    break;
                }
                case "MP4": case "MOV": case "WEBM":
                {
                    // Film strip: blue frame, sprocket holes, white play badge.
                    r.FillRoundedRect(tile, 10.0f, Color.FromArgb(255, 47, 107, 255));
                    using (var hole = new SolidBrush(Color.FromArgb(200, 18, 24, 46)))
                    {
                        for (int i = 0; i < 4; ++i)
                        {
                            g.FillRectangle(hole, tile.X + 7.0f + i * 12.0f, tile.Y + 5.0f, 6.0f, 4.0f);
                            g.FillRectangle(hole, tile.X + 7.0f + i * 12.0f, tile.Bottom - 9.0f, 6.0f, 4.0f);
                        }
                    }
                    r.FillCircle(tile.X + 29.0f, tile.Y + 29.0f, 13.0f, Color.FromArgb(240, 255, 255, 255));
                    using (var tri = new SolidBrush(Color.FromArgb(255, 20, 46, 110)))
                        g.FillPolygon(tri, new[] { new PointF(tile.X + 25.0f, tile.Y + 23.0f), new PointF(tile.X + 34.0f, tile.Y + 29.0f), new PointF(tile.X + 25.0f, tile.Y + 35.0f) });
                    break;
                }
                case "MP3": case "WAV": case "M4A": case "FLAC":
                {
                    r.FillRoundedRect(tile, 10.0f, Color.FromArgb(255, 18, 18, 21));
                    r.DrawCircle(tile.X + 29.0f, tile.Y + 29.0f, 25.0f, Color.FromArgb(26, 255, 255, 255), 1.0f);
                    r.DrawCircle(tile.X + 29.0f, tile.Y + 29.0f, 20.0f, Color.FromArgb(22, 255, 255, 255), 1.0f);
                    r.DrawCircle(tile.X + 29.0f, tile.Y + 29.0f, 15.0f, Color.FromArgb(18, 255, 255, 255), 1.0f);
                    r.FillCircle(tile.X + 29.0f, tile.Y + 29.0f, 10.0f, Color.FromArgb(255, 232, 67, 111));
                    r.FillCircle(tile.X + 29.0f, tile.Y + 29.0f, 1.8f, Color.FromArgb(255, 14, 14, 16));
                    break;
                }
                default:
                {
                    string cleanExt = string.IsNullOrWhiteSpace(ext) ? "FILE" : ext.Trim().ToUpperInvariant();
                    if (cleanExt.Length > 5) cleanExt = cleanExt.Substring(0, 5);
                    (Color PageBg, Color LineCol, Color BadgeCol) palette = cleanExt switch
                    {
                        "APK" or "AAB" => (Color.FromArgb(255, 224, 248, 232), Color.FromArgb(120, 42, 138, 78), Color.FromArgb(255, 42, 184, 96)),
                        "EXE" or "MSI" or "APPX" or "BAT" or "CMD" or "PS1" => (Color.FromArgb(255, 224, 236, 252), Color.FromArgb(120, 56, 102, 178), Color.FromArgb(255, 48, 118, 240)),
                        "ZIP" or "RAR" or "7Z" or "TAR" or "GZ" or "ISO" => (Color.FromArgb(255, 244, 234, 212), Color.FromArgb(120, 156, 122, 62), Color.FromArgb(255, 206, 144, 38)),
                        "DOC" or "DOCX" or "RTF" or "TXT" or "MD" or "LOG" => (Color.FromArgb(255, 232, 240, 252), Color.FromArgb(120, 74, 112, 168), Color.FromArgb(255, 52, 120, 246)),
                        "XLS" or "XLSX" or "CSV" => (Color.FromArgb(255, 224, 246, 234), Color.FromArgb(120, 46, 132, 86), Color.FromArgb(255, 24, 158, 88)),
                        "PPT" or "PPTX" => (Color.FromArgb(255, 252, 234, 222), Color.FromArgb(120, 178, 92, 48), Color.FromArgb(255, 234, 94, 34)),
                        "CS" or "JS" or "TS" or "PY" or "RS" or "JAVA" or "CPP" or "C" or "H" or "JSON" or "XML" or "YAML" or "HTML" or "CSS" =>
                            (Color.FromArgb(255, 238, 230, 252), Color.FromArgb(120, 110, 78, 176), Color.FromArgb(255, 132, 74, 236)),
                        "PDF" => (Color.FromArgb(255, 250, 224, 228), Color.FromArgb(120, 170, 76, 86), Color.FromArgb(255, 220, 52, 62)),
                        _ => (Color.FromArgb(255, 236, 238, 244), Color.FromArgb(120, 110, 118, 136), Color.FromArgb(255, 92, 102, 122))
                    };
                    var page = new RectangleF(tile.X + (tile.Width - 38.0f) * 0.5f, tile.Y + (tile.Height - 48.0f) * 0.5f, 38.0f, 48.0f);
                    r.FillRoundedRect(page, 5.0f, palette.PageBg);
                    using (var line = new SolidBrush(palette.LineCol))
                    {
                        g.FillRectangle(line, page.X + 7.0f, page.Y + 11.0f, 22.0f, 2.2f);
                        g.FillRectangle(line, page.X + 7.0f, page.Y + 17.0f, 16.0f, 2.2f);
                        g.FillRectangle(line, page.X + 7.0f, page.Y + 23.0f, 19.0f, 2.2f);
                    }
                    var pill = new RectangleF(page.X + 3.0f, page.Bottom - 16.0f, page.Width - 6.0f, 12.5f);
                    r.FillRoundedRect(pill, 3.5f, palette.BadgeCol);
                    r.DrawTextStr(cleanExt, pill, cleanExt.Length >= 4 ? 6.6f : 7.4f, true,
                        Color.White, mono: true, hAlign: StringAlignment.Center);
                    break;
                }
            }
        }

        // The demo's own artwork, embedded at capture resolution and blitted 1:1.
        // Loaded once, then reused; a missing resource just falls back to drawing.
        private static readonly Dictionary<string, Bitmap> ArtCache = new();

        private static readonly Dictionary<string, Bitmap> ShelfThumbCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> ShelfThumbPending = new(StringComparer.OrdinalIgnoreCase);

        // Harness (`--shelf-test`): how many real photo thumbnails the background
        // loader has ready, so a test can prove the photo still reaches the tile.
        internal static int ShelfThumbCacheCount
        {
            get { lock (ShelfThumbCache) return ShelfThumbCache.Count; }
        }

        // The paint path must never decode a photo. A cloud placeholder or a 4K
        // capture took long enough to look like a freeze while the shelf changed,
        // so the first frame draws the vector art, a background thread decodes the
        // picture once, and the next frame swaps in the real thumbnail.
        private static Bitmap? LoadShelfImageThumb(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) return null;
            lock (ShelfThumbCache)
            {
                if (ShelfThumbCache.TryGetValue(fullPath, out Bitmap? cached)) return cached;
                if (!ShelfThumbPending.Add(fullPath)) return null;
            }
            System.Threading.Tasks.Task.Run(() =>
            {
                Bitmap? thumb = null;
                try
                {
                    if (File.Exists(fullPath))
                    {
                        using var src = Image.FromFile(fullPath);
                        thumb = new Bitmap(96, 80);
                        using (var tg = Graphics.FromImage(thumb))
                        {
                            tg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            tg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            // Center-crop cover fill so photos look crisp inside the Polaroid frame
                            float scale = MathF.Max(96.0f / Math.Max(1, src.Width), 80.0f / Math.Max(1, src.Height));
                            float dw = src.Width * scale, dh = src.Height * scale;
                            tg.DrawImage(src, (96.0f - dw) * 0.5f, (80.0f - dh) * 0.5f, dw, dh);
                        }
                    }
                }
                catch { thumb?.Dispose(); thumb = null; }
                lock (ShelfThumbCache)
                {
                    ShelfThumbPending.Remove(fullPath);
                    if (thumb == null) return;
                    if (ShelfThumbCache.Count > 24)
                    {
                        foreach (Bitmap b in ShelfThumbCache.Values) b.Dispose();
                        ShelfThumbCache.Clear();
                    }
                    ShelfThumbCache[fullPath] = thumb;
                }
                // Wake the island so the real thumbnail replaces the vector art.
                try { WindowsSystemHooks.RequestUiWake(); } catch { }
            });
            return null;
        }

        private static Bitmap? Art(string name)
        {
            lock (ArtCache)
            {
                if (ArtCache.TryGetValue(name, out Bitmap? cached)) return cached;
                try
                {
                    using Stream? s = typeof(IslandTabsRenderer).Assembly
                        .GetManifestResourceStream("OpenPixel.Island." + name + ".png");
                    if (s == null) return null;
                    var bmp = new Bitmap(s);
                    ArtCache[name] = bmp;
                    return bmp;
                }
                catch { return null; }
            }
        }

        // The clipboard's file line truncates at the tail ("openpixel-dem…"), the way
        // the demo's sample card does, rather than preserving the extension.
        private static string EndEllipsis(string name, int maxLength)
        {
            if (string.IsNullOrEmpty(name) || name.Length <= maxLength) return name ?? "";
            return name.Substring(0, Math.Max(1, maxLength - 1)) + "\u2026";
        }

        // Keeps both ends of a long file name visible, the way the shelf does.
        private static string MiddleEllipsis(string name, int maxLength)
        {
            if (string.IsNullOrEmpty(name) || name.Length <= maxLength) return name ?? "";
            int front = Math.Max(3, maxLength - 5);
            return name.Substring(0, front) + "\u2026" + name.Substring(name.Length - 3);
        }



        // ====================================================================
        // 2x2 Island Widget Slot Renderer (Today, Focus timer, Weather,
        // System stats with sparklines, Clock, To do, Photos, Batteries)
        // ====================================================================
        public static void RenderIslandWidgetSlot(
            LiquidGlassRenderer r, GlobalAppState state, AppSettings s, ThemeSpec theme,
            string widgetId, RectangleF t, Action<WidgetType> onToggleDesktopWidget)
        {
            // Keep notch-pinned & island widgets in the crisp notch theme (never tint them
            // with desktop wallpaper widget colors like pink/neon from DayClockAccentColorArgb).

            // Liquid Glass / Acrylic: translucent crystal glass tiles with subtle top specular sheen (never solid black!)
            bool glassTile = theme.IsGlass || s.Theme == SurfaceTheme.Acrylic;
            if (glassTile)
            {
                r.FillRoundedRect(t, 14.0f, Color.FromArgb(30, 255, 255, 255));
                using (var tp = RoundedRectPath(t, 14.0f))
                using (var sheen = new LinearGradientBrush(
                    new RectangleF(t.X, t.Y, t.Width, Math.Max(4.0f, t.Height * 0.55f)),
                    Color.FromArgb(34, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90.0f))
                {
                    Region prevC = r.G.Clip;
                    r.G.SetClip(tp, CombineMode.Intersect);
                    r.G.FillRectangle(sheen, t.X, t.Y, t.Width, t.Height * 0.55f);
                    r.G.Clip = prevC;
                }
                r.DrawRoundedRect(t, 14.0f, Color.FromArgb(66, 255, 255, 255), 1.0f);
            }
            else
            {
                Color tileBg = theme.IsLight ? Color.FromArgb(26, 12, 12, 14) : Color.FromArgb(32, 255, 255, 255);
                r.FillRoundedRect(t, 14.0f, tileBg);
                r.DrawRoundedRect(t, 14.0f, theme.IsLight ? Color.FromArgb(26, 12, 12, 14) : Color.FromArgb(28, 255, 255, 255), 1.0f);
            }

            WidgetType mappedType = widgetId switch
            {
                "dayclock" => WidgetType.DayClock,
                "calendar" => WidgetType.Calendar,
                "focus" => WidgetType.FocusTimer,
                "weather" => WidgetType.MinimalWeather,
                "stats" => WidgetType.PcStats,
                "clock" => WidgetType.WorldClock,
                "todo" => WidgetType.TodoList,
                "photos" => WidgetType.Photos,
                "batteries" => WidgetType.Batteries,
                "nowplaying" => WidgetType.NowPlaying,
                "analogclock" => WidgetType.AnalogClock,
                "flipclock" => WidgetType.FlipClock,
                "netspeed" => WidgetType.NetSpeed,
                "countdown" => WidgetType.Countdown,
                "quote" => WidgetType.DailyQuote,
                "friends" => WidgetType.OnlineFriends,
                "minimalclock" => WidgetType.MinimalClock,
                "vinylplayer" => WidgetType.VinylPlayer,
                "albumcard" => WidgetType.AlbumCard,
                "lyricscard" => WidgetType.LyricsCard,
                _ => WidgetType.DayClock
            };

            // Dedicated top-right desktop-pin toggle button (so clicking inside Calendar/Focus/Todo/etc.
            // interacts with the widget instead of accidentally removing your desktop widget!)
            if (onToggleDesktopWidget != null && GlobalAppState.IsWidgetPinnableToNotch(widgetId))
            {
                var pinBtn = new RectangleF(t.Right - 27.0f, t.Y + 5.0f, 22.0f, 22.0f);
                float pinHov = EaseHover(state, $"island-wpin-{widgetId}", r.IsHovered(pinBtn, state.PointerDipX, state.PointerDipY));
                bool isPinned = state.Settings.PinnedNotchWidgets != null &&
                                state.Settings.PinnedNotchWidgets.Exists(w => string.Equals(w, widgetId, StringComparison.OrdinalIgnoreCase));
                if (pinHov > 0.01f || isPinned)
                {
                    r.FillRoundedRect(pinBtn, 7.0f, isPinned
                        ? Color.FromArgb((int)(52 + 30 * pinHov), theme.Accent.R, theme.Accent.G, theme.Accent.B)
                        : Color.FromArgb((int)(32 * pinHov), theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                }
                r.DrawLucideIcon("pin", pinBtn.X + 11.0f, pinBtn.Y + 11.0f, 10.5f,
                    isPinned ? theme.Accent : Color.FromArgb((int)(140 + 110 * pinHov), theme.TextMuted.R, theme.TextMuted.G, theme.TextMuted.B), 1.6f);
                string capWidPin = widgetId;
                r.AddHitRegion($"island-wpin-{widgetId}", pinBtn, () =>
                {
                    state.TogglePinnedNotchWidget(capWidPin);
                    ConfigManager.SaveAtomic(state);
                    WindowsSystemHooks.RequestUiWake();
                });
            }

            switch (widgetId)
            {
                case "dayclock":
                {
                    // Exact custom lined Anurati weekday font + Quicksand date & time matching the home-screen Day Clock
                    DateTime now = DateTime.Now;
                    Color inkCol = Color.FromArgb(s.DayClockAccentColorArgb);
                    if (inkCol.A < 30 || theme.IsLight) inkCol = theme.TextPrimary;
                    string weekday = now.ToString("dddd", System.Globalization.CultureInfo.InvariantCulture).ToUpperInvariant();
                    string dateStr = now.ToString("dd MMMM, yyyy.", System.Globalization.CultureInfo.InvariantCulture).ToUpperInvariant();
                    string timeStr = s.Use24HourClock
                        ? now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                        : now.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
                    if (s.DayClockShowDashes) timeStr = $"- {timeStr} -";

                    float cx = t.X + t.Width * 0.5f;
                    float daySz = Math.Clamp(t.Height * 0.25f, 13.0f, 20.0f);
                    UiFonts.DrawSkiaTrackedText(r.G, useAnurati: true, daySz, weekday, cx, t.Y + 10.0f, 3.0f, inkCol);
                    float dateSz = Math.Clamp(t.Height * 0.13f, 9.0f, 12.0f);
                    UiFonts.DrawSkiaTrackedText(r.G, useAnurati: false, dateSz, dateStr, cx, t.Y + t.Height * 0.46f, 1.0f, Color.FromArgb(210, inkCol.R, inkCol.G, inkCol.B));
                    float timeSz = Math.Clamp(t.Height * 0.14f, 9.5f, 12.5f);
                    UiFonts.DrawSkiaTrackedText(r.G, useAnurati: false, timeSz, timeStr, cx, t.Y + t.Height * 0.69f, 1.0f, inkCol);
                    break;
                }

                case "calendar":
                {
                    DateTime today = DateTime.Today;
                    int week = System.Globalization.ISOWeek.GetWeekOfYear(today);
                    Color accentPill = theme.Accent;

                    if (t.Height >= 115.0f)
                    {
                        // Full-month real calendar view (when pinned to notch top, in tabbed mode, or expanded)
                        DateTime viewMonth = new DateTime(today.Year, today.Month, 1).AddMonths(_calendarMonthOffset);
                        int daysInMonth = DateTime.DaysInMonth(viewMonth.Year, viewMonth.Month);
                        int startDow = (int)viewMonth.DayOfWeek;

                        r.DrawTextStr(viewMonth.ToString("MMMM yyyy"), new RectangleF(t.X + 12, t.Y + 4, t.Width - 128, 20), 11.4f, true, theme.TextPrimary);

                        if (_calendarMonthOffset != 0)
                        {
                            var todayBtn = new RectangleF(t.Right - 104, t.Y + 4, 44, 19);
                            r.FillRoundedRect(todayBtn, 6.0f, Color.FromArgb(34, accentPill.R, accentPill.G, accentPill.B));
                            r.DrawTextStr("Today", todayBtn, 8.0f, true, accentPill, hAlign: StringAlignment.Center);
                            r.AddHitRegion("w-cal-today", todayBtn, () => _calendarMonthOffset = 0);
                        }

                        var prevBtn = new RectangleF(t.Right - 54, t.Y + 4, 22, 19);
                        var nextBtn = new RectangleF(t.Right - 28, t.Y + 4, 22, 19);
                        r.FillRoundedRect(prevBtn, 6.0f, Color.FromArgb(26, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                        r.FillRoundedRect(nextBtn, 6.0f, Color.FromArgb(26, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                        r.DrawTextStr("\u2039", prevBtn, 11.0f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.DrawTextStr("\u203A", nextBtn, 11.0f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.AddHitRegion("w-cal-prev", prevBtn, () => _calendarMonthOffset--);
                        r.AddHitRegion("w-cal-next", nextBtn, () => _calendarMonthOffset++);

                        string[] dows = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
                        float gridX = t.X + 8.0f;
                        float colW = (t.Width - 16.0f) / 7.0f;
                        float dowY = t.Y + 26.0f;
                        for (int d = 0; d < 7; ++d)
                        {
                            r.DrawTextStr(dows[d], new RectangleF(gridX + d * colW, dowY, colW, 14), 7.8f, true, theme.TextMuted, hAlign: StringAlignment.Center);
                        }

                        int totalCells = startDow + daysInMonth;
                        int rows = (int)Math.Ceiling(totalCells / 7.0);
                        float gridTop = dowY + 15.0f;
                        float rowH = Math.Min(20.0f, (t.Bottom - gridTop - 4.0f) / Math.Max(4, rows));
                        for (int day = 1; day <= daysInMonth; ++day)
                        {
                            int cell = startDow + (day - 1);
                            int col = cell % 7;
                            int row = cell / 7;
                            var cellR = new RectangleF(gridX + col * colW + 2.0f, gridTop + row * rowH, colW - 4.0f, rowH - 1.5f);
                            bool isToday = viewMonth.Year == today.Year && viewMonth.Month == today.Month && day == today.Day;
                            if (isToday)
                            {
                                r.FillRoundedRect(cellR, 6.0f, accentPill);
                            }
                            r.DrawTextStr(day.ToString(), cellR, 8.6f, isToday,
                                isToday ? ThemeSpec.AdaptiveInkForBackground(accentPill) : theme.TextPrimary,
                                mono: true, hAlign: StringAlignment.Center);
                        }
                        break;
                    }

                    // Compact 2x2 Today tile: always shows real DateTime.Today + "Full" button to open full-month calendar
                    r.DrawTextStr(today.Day.ToString(), new RectangleF(t.X + 10, t.Y + 2, 42, 26), 19.0f, true, theme.TextPrimary);
                    r.DrawTextStr(today.ToString("ddd").ToUpperInvariant(), new RectangleF(t.X + 44, t.Y + 4, 42, 12), 8.2f, true, accentPill);
                    r.DrawTextStr(today.ToString("MMM yyyy").ToUpperInvariant(), new RectangleF(t.X + 44, t.Y + 15, 68, 12), 7.8f, false, theme.TextMuted);

                    float fullW = 34.0f + TranslatedExtra(r, state, "Full", 7.6f, true);
                    var fullBtn = new RectangleF(t.Right - fullW - 8.0f, t.Y + 5, fullW, 16);
                    r.FillRoundedRect(fullBtn, 6.0f, Color.FromArgb(28, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                    r.DrawTextStr("Full", fullBtn, 7.6f, true, theme.TextMuted, hAlign: StringAlignment.Center);
                    r.AddHitRegion("w-cal-full", fullBtn, () =>
                    {
                        _calendarMonthOffset = 0;
                        state.SelectPinnedWidget("calendar");
                    });

                    string[] shortDows = { "S", "M", "T", "W", "T", "F", "S" };
                    int todayDow = (int)today.DayOfWeek;
                    DateTime sunday = today.AddDays(-todayDow);
                    float cColW = (t.Width - 14.0f) / 7.0f;
                    for (int d = 0; d < 7; ++d)
                    {
                        DateTime cellDate = sunday.AddDays(d);
                        float dx = t.X + 7.0f + d * cColW;
                        bool isToday = cellDate.Date == today;
                        var dayBox = new RectangleF(dx + 1, t.Y + 31, cColW - 2, 30);
                        if (isToday)
                        {
                            r.FillRoundedRect(dayBox, 8.0f, accentPill);
                        }
                        Color fg = isToday ? ThemeSpec.AdaptiveInkForBackground(accentPill) : theme.TextMuted;
                        r.DrawTextStr(shortDows[d], new RectangleF(dx, t.Y + 32, cColW, 13), 7.6f, isToday, fg, hAlign: StringAlignment.Center);
                        r.DrawTextStr(cellDate.Day.ToString(), new RectangleF(dx, t.Y + 45, cColW, 14), 8.5f, isToday,
                            isToday ? fg : theme.TextPrimary, mono: true, hAlign: StringAlignment.Center);
                    }
                    break;
                }

                case "focus":
                {
                    // Live interactive Focus timer: circular ring + ticking countdown + editable topic + Play/Pause/Reset/-/+
                    int totalSec = Math.Max(60, state.FocusTimerTotalMin * 60);
                    int remSec = Math.Clamp(state.FocusTimerRemainingSec, 0, totalSec);
                    float frac = Math.Clamp(remSec / (float)totalSec, 0.0f, 1.0f);

                    float ringD = Math.Min(50.0f, t.Height - 16.0f);
                    var ring = new RectangleF(t.X + 10, t.Y + (t.Height - ringD) * 0.5f, ringD, ringD);
                    using (var trackPen = new Pen(Color.FromArgb(48, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 2.8f))
                        r.G.DrawEllipse(trackPen, ring);
                    if (frac > 0.005f)
                    {
                        using var progPen = new Pen(theme.Accent, 2.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                        r.G.DrawArc(progPen, ring, -90.0f, 360.0f * frac);
                    }
                    r.DrawTextStr(FormatTimeSec(remSec), ring, 9.6f, true, theme.TextPrimary, mono: true, hAlign: StringAlignment.Center);

                    float tx = ring.Right + 10.0f;
                    string topic = string.IsNullOrWhiteSpace(state.FocusTimerLabel) || state.FocusTimerLabel == "focus"
                        ? "Focus timer" : state.FocusTimerLabel;
                    var topicRect = new RectangleF(tx, t.Y + 6, t.Right - tx - 8, 17);
                    r.DrawTextStr(topic, topicRect, 10.8f, true, theme.TextPrimary);
                    r.AddHitRegion("w-focus-topic", topicRect, () =>
                    {
                        string next = TextPromptForm.Ask("Focus topic", "Label for your focus session:", topic == "Focus timer" ? "" : topic);
                        if (next != null) state.FocusTimerLabel = string.IsNullOrWhiteSpace(next) ? "Focus timer" : next.Trim();
                    });
                    r.DrawTextStr(state.FocusTimerTotalMin + " + " + state.FocusTimerBreakMin + " " + Localization.T("min"),
                        new RectangleF(tx, t.Y + 23, t.Right - tx - 8, 14), 9.0f, false, theme.TextMuted);

                    float btnY = t.Bottom - 16.0f;
                    var playRect = new RectangleF(tx, btnY - 10, 20, 20);
                    r.FillCircle(tx + 10, btnY, 10.0f, theme.TextPrimary);
                    r.DrawLucideIcon(state.FocusTimerRunning ? "pause" : "play", tx + 10.5f, btnY, 8.2f,
                        ThemeSpec.AdaptiveInkForBackground(theme.TextPrimary), 1.5f);
                    r.AddHitRegion("w-focus-play", playRect, () =>
                    {
                        state.FocusTimerRunning = !state.FocusTimerRunning;
                        if (state.FocusTimerRunning && state.FocusTimerRemainingSec <= 0)
                            state.FocusTimerRemainingSec = state.FocusTimerTotalMin * 60;
                    });

                    var resetRect = new RectangleF(tx + 24, btnY - 9, 20, 18);
                    r.FillRoundedRect(resetRect, 6.0f, Color.FromArgb(28, 255, 255, 255));
                    r.DrawTextStr("\u21BA", resetRect, 10.5f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                    r.AddHitRegion("w-focus-reset", resetRect, () =>
                    {
                        state.FocusTimerRunning = false;
                        state.FocusTimerRemainingSec = state.FocusTimerTotalMin * 60;
                    });

                    var minusRect = new RectangleF(tx + 48, btnY - 9, 22, 18);
                    r.FillRoundedRect(minusRect, 6.0f, Color.FromArgb(32, 255, 255, 255));
                    r.DrawTextStr("\u2212", minusRect, 10.5f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                    r.AddHitRegion("w-focus-minus", minusRect, () =>
                    {
                        state.FocusTimerTotalMin = Math.Max(5, state.FocusTimerTotalMin - 5);
                        if (!state.FocusTimerRunning) state.FocusTimerRemainingSec = state.FocusTimerTotalMin * 60;
                    });

                    var plusRect = new RectangleF(tx + 74, btnY - 9, 22, 18);
                    r.FillRoundedRect(plusRect, 6.0f, Color.FromArgb(32, 255, 255, 255));
                    r.DrawTextStr("+", plusRect, 10.5f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                    r.AddHitRegion("w-focus-plus", plusRect, () =>
                    {
                        state.FocusTimerTotalMin = Math.Min(90, state.FocusTimerTotalMin + 5);
                        if (!state.FocusTimerRunning) state.FocusTimerRemainingSec = state.FocusTimerTotalMin * 60;
                    });
                    break;
                }

                case "weather":
                {
                    // Exact match to OpenPixel glass Weather widget: clean Liquid Glass, huge temp + outline cloud, thin divider, Cloudy + H/L
                    r.DrawTextStr($"{s.WeatherTempC}\u00B0", new RectangleF(t.X + 12, t.Y + 4, 78, 34), 24.0f, true, theme.TextPrimary);
                    r.DrawLucideIcon("cloud", t.Right - 24, t.Y + 21, 19.0f, theme.TextPrimary, 1.6f);
                    r.DrawLine(t.X + 12, t.Bottom - 23, t.Right - 12, t.Bottom - 23, Color.FromArgb(32, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.0f);
                    r.DrawTextStr("Cloudy", new RectangleF(t.X + 12, t.Bottom - 20, t.Width - 94, 17), 9.8f, false, theme.TextMuted);
                    r.DrawTextStr($"H {s.WeatherHighC}\u00B0 L {s.WeatherLowC}\u00B0", new RectangleF(t.Right - 84, t.Bottom - 20, 72, 17), 9.6f, false, theme.TextMuted, hAlign: StringAlignment.Far);
                    break;
                }

                case "stats":
                {
                    // Sleek modern CPU / GPU / RAM telemetry widget (circular rings when full-size, crisp capsule bars in 2x2)
                    float cpu = Math.Clamp(state.Telemetry.CpuPercent, 0, 100);
                    float gpu = Math.Clamp(state.Telemetry.GpuPercent, 0, 100);
                    float ram = Math.Clamp(state.Telemetry.RamPercent, 0, 100);
                    Color cpuCol = Color.FromArgb(255, 56, 189, 248);   // Crisp Sky Blue
                    Color gpuCol = Color.FromArgb(255, 168, 85, 247);   // Crisp Violet
                    Color ramCol = ram >= 82 ? Color.FromArgb(255, 248, 113, 113) : Color.FromArgb(255, 52, 211, 153); // Emerald / Coral

                    string downStr = state.Telemetry.NetDownKbps >= 1024.0f
                        ? $"{state.Telemetry.NetDownKbps / 1024.0f:0.0} MB/s"
                        : (state.Telemetry.NetDownKbps >= 1.0f ? $"{(int)MathF.Round(state.Telemetry.NetDownKbps)} KB/s" : $"{(int)MathF.Round(state.Telemetry.NetDownKbps * 1024)} B/s");
                    string upStr = state.Telemetry.NetUpKbps >= 1024.0f
                        ? $"{state.Telemetry.NetUpKbps / 1024.0f:0.0} MB/s"
                        : (state.Telemetry.NetUpKbps >= 1.0f ? $"{(int)MathF.Round(state.Telemetry.NetUpKbps)} KB/s" : $"{(int)MathF.Round(state.Telemetry.NetUpKbps * 1024)} B/s");

                    if (t.Height >= 115.0f)
                    {
                        var memSnap = MemoryOptimizerService.GetSnapshot(refreshTopApps: false);
                        if (s.SystemStatsPieChart)
                        {
                            // Sleek CPU / GPU / RAM Pie Chart + Legend
                            float pieD = Math.Min(92.0f, t.Height - 44.0f);
                            float pieX = t.X + 20.0f;
                            float pieY = t.Y + (t.Height - 28.0f - pieD) * 0.5f + 2.0f;
                            var pieRect = new RectangleF(pieX, pieY, pieD, pieD);
                            float sum = Math.Max(1.0f, cpu + gpu + ram);
                            float cpuDeg = (cpu / sum) * 360.0f;
                            float gpuDeg = (gpu / sum) * 360.0f;
                            float ramDeg = Math.Max(1.0f, 360.0f - cpuDeg - gpuDeg);

                            using (var bCpu = new SolidBrush(cpuCol)) r.G.FillPie(bCpu, pieRect, -90.0f, Math.Max(2.0f, cpuDeg));
                            using (var bGpu = new SolidBrush(gpuCol)) r.G.FillPie(bGpu, pieRect, -90.0f + cpuDeg, Math.Max(2.0f, gpuDeg));
                            using (var bRam = new SolidBrush(ramCol)) r.G.FillPie(bRam, pieRect, -90.0f + cpuDeg + gpuDeg, Math.Max(2.0f, ramDeg));
                            // Center glass cutout for modern donut-pie look
                            float holeD = pieD * 0.48f;
                            var holeR = new RectangleF(pieX + (pieD - holeD) * 0.5f, pieY + (pieD - holeD) * 0.5f, holeD, holeD);
                            using (var bHole = new SolidBrush(Color.FromArgb(210, 16, 18, 24))) r.G.FillEllipse(bHole, holeR);
                            int avgLoad = (int)MathF.Round((cpu + gpu + ram) / 3.0f);
                            r.DrawTextStr($"{avgLoad}%", new RectangleF(holeR.X, holeR.Y + holeD * 0.24f, holeD, 18), 10.5f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                            r.DrawTextStr("LOAD", new RectangleF(holeR.X, holeR.Y + holeD * 0.56f, holeD, 12), 6.5f, true, theme.TextMuted, hAlign: StringAlignment.Center);

                            float legX = pieRect.Right + 18.0f;
                            float legW = Math.Max(110.0f, t.Right - legX - 14.0f);
                            (string Name, float Pct, string Extra, Color Col)[] legend =
                            {
                                ("CPU", cpu, state.Telemetry.CpuTempC > 0 ? $"{(int)MathF.Round(state.Telemetry.CpuTempC)}\u00B0C" : "Processor", cpuCol),
                                ("GPU", gpu, state.Telemetry.GpuTempC > 0 ? $"{(int)MathF.Round(state.Telemetry.GpuTempC)}\u00B0C" : "Graphics", gpuCol),
                                ("RAM", ram, memSnap.TotalBytes > 0 ? MemoryOptimizerService.FormatBytes(memSnap.UsedBytes) : "Memory", ramCol)
                            };
                            float ly = pieY + 4.0f;
                            float lStep = Math.Max(26.0f, (pieD - 8.0f) / 3.0f);
                            for (int li = 0; li < 3; ++li)
                            {
                                r.FillCircle(legX + 5.0f, ly + 8.0f, 4.5f, legend[li].Col);
                                r.DrawTextStr(legend[li].Name, new RectangleF(legX + 16.0f, ly, 42.0f, 18.0f), 9.5f, true, theme.TextPrimary);
                                r.DrawTextStr(legend[li].Extra, new RectangleF(legX + 58.0f, ly + 1.0f, Math.Max(40.0f, legW - 102.0f), 16.0f), 8.5f, false, theme.TextMuted);
                                r.DrawTextStr($"{(int)MathF.Round(legend[li].Pct)}%", new RectangleF(legX + legW - 44.0f, ly, 44.0f, 18.0f), 10.0f, true, legend[li].Col, mono: true, hAlign: StringAlignment.Far);
                                ly += lStep;
                            }
                        }
                        else
                        {
                            (string Label, float Pct, string Sub, Color Col)[] rings =
                            {
                                ("CPU", cpu, state.Telemetry.CpuTempC > 0 ? $"{(int)MathF.Round(state.Telemetry.CpuTempC)}\u00B0C" : "Processor", cpuCol),
                                ("GPU", gpu, state.Telemetry.GpuTempC > 0 ? $"{(int)MathF.Round(state.Telemetry.GpuTempC)}\u00B0C" : "Graphics", gpuCol),
                                ("RAM", ram, memSnap.TotalBytes > 0 ? $"{MemoryOptimizerService.FormatBytes(memSnap.UsedBytes)}" : "Memory", ramCol)
                            };

                            float colGap = 10.0f;
                            float colW = (t.Width - 24.0f - colGap * 2.0f) / 3.0f;
                            float cardH = Math.Max(82.0f, t.Height - 44.0f);
                            float ringD = Math.Min(56.0f, Math.Min(colW - 20.0f, cardH - 30.0f));
                            for (int ri = 0; ri < 3; ++ri)
                            {
                                var subCard = new RectangleF(t.X + 12.0f + ri * (colW + colGap), t.Y + 8.0f, colW, cardH);
                                r.FillRoundedRect(subCard, 12.0f, Color.FromArgb(20, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                                r.DrawRoundedRect(subCard, 12.0f, Color.FromArgb(36, rings[ri].Col.R, rings[ri].Col.G, rings[ri].Col.B), 1.0f);
                                float cx = subCard.X + subCard.Width * 0.5f;
                                var rr = new RectangleF(cx - ringD * 0.5f, subCard.Y + 8.0f, ringD, ringD);
                                using (var bgP = new Pen(Color.FromArgb(28, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 5.5f))
                                    r.G.DrawArc(bgP, rr, 0, 360);
                                using (var fgP = new Pen(rings[ri].Col, 5.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                                    r.G.DrawArc(fgP, rr, -90.0f, Math.Max(6.0f, rings[ri].Pct * 3.6f));
                                r.DrawTextStr($"{(int)MathF.Round(rings[ri].Pct)}%", new RectangleF(rr.X, rr.Y + ringD * 0.26f, ringD, 18), 11.5f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                                r.DrawTextStr(rings[ri].Label, new RectangleF(rr.X, rr.Y + ringD * 0.55f, ringD, 13), 7.6f, true, rings[ri].Col, hAlign: StringAlignment.Center);
                                r.DrawTextStr(rings[ri].Sub, new RectangleF(subCard.X + 4, rr.Bottom + 5.0f, subCard.Width - 8, 15), 8.2f, false, theme.TextMuted, hAlign: StringAlignment.Center);
                            }
                        }

                        var modePill = new RectangleF(t.Right - 64, t.Bottom - 26, 52, 20);
                        r.FillRoundedRect(modePill, 7.0f, Color.FromArgb(30, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                        r.DrawTextStr(s.SystemStatsPieChart ? "Rings" : "Pie", modePill, 8.2f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                        r.AddHitRegion("stats-mode", modePill, () =>
                        {
                            s.SystemStatsPieChart = !s.SystemStatsPieChart;
                            ConfigManager.SaveAtomic(state);
                        });

                        var netBar = new RectangleF(t.X + 12, t.Bottom - 26, t.Width - 82, 20);
                        r.FillRoundedRect(netBar, 7.0f, Color.FromArgb(22, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                        r.DrawTextStr($"\u2193 {downStr}", new RectangleF(netBar.X + 10, netBar.Y, netBar.Width * 0.5f - 10, netBar.Height), 8.4f, true, theme.TextPrimary, mono: true);
                        r.DrawTextStr($"\u2191 {upStr}", new RectangleF(netBar.X + netBar.Width * 0.5f, netBar.Y, netBar.Width * 0.5f - 10, netBar.Height), 8.4f, true, theme.TextMuted, mono: true, hAlign: StringAlignment.Far);
                        break;
                    }

                    // Compact 2x2 tile: clean capsule progress bars (CPU / GPU / RAM) + network footer
                    (string Name, float Pct, string Extra, Color Col)[] rows =
                    {
                        ("CPU", cpu, state.Telemetry.CpuTempC > 0 ? $" {(int)MathF.Round(state.Telemetry.CpuTempC)}\u00B0" : "", cpuCol),
                        ("GPU", gpu, state.Telemetry.GpuTempC > 0 ? $" {(int)MathF.Round(state.Telemetry.GpuTempC)}\u00B0" : "", gpuCol),
                        ("RAM", ram, "", ramCol)
                    };
                    float ry = t.Y + 7.0f;
                    float barX = t.X + 42.0f;
                    float valW = 50.0f;
                    float barW = Math.Max(36.0f, t.Width - 42.0f - valW - 14.0f);
                    for (int ri = 0; ri < 3; ++ri)
                    {
                        r.DrawTextStr(rows[ri].Name, new RectangleF(t.X + 10, ry, 30, 14), 8.0f, true, rows[ri].Col);
                        var track = new RectangleF(barX, ry + 4.5f, barW, 5.0f);
                        r.FillRoundedRect(track, 2.5f, Color.FromArgb(30, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                        float fillW = Math.Max(4.0f, barW * (rows[ri].Pct / 100.0f));
                        r.FillRoundedRect(new RectangleF(track.X, track.Y, fillW, 5.0f), 2.5f, rows[ri].Col);
                        r.DrawTextStr($"{(int)MathF.Round(rows[ri].Pct)}%{rows[ri].Extra}", new RectangleF(t.Right - valW - 8, ry, valW, 14), 8.0f, true, theme.TextPrimary, mono: true, hAlign: StringAlignment.Far);
                        ry += 14.5f;
                    }
                    r.DrawLine(t.X + 10, t.Bottom - 19, t.Right - 10, t.Bottom - 19, Color.FromArgb(24, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.0f);
                    r.DrawTextStr($"\u2193 {downStr}", new RectangleF(t.X + 10, t.Bottom - 16, (t.Width - 24) * 0.5f, 14), 7.8f, false, theme.TextMuted, mono: true);
                    r.DrawTextStr($"\u2191 {upStr}", new RectangleF(t.X + 12 + (t.Width - 24) * 0.5f, t.Bottom - 16, (t.Width - 24) * 0.5f, 14), 7.8f, false, theme.TextMuted, mono: true, hAlign: StringAlignment.Far);
                    break;
                }

                case "clock":
                {
                    // Exact match to OpenPixel glass Clock widget: "2:54 PM | SAT" over "🌐 London   10:54 PM +8h"
                    DateTime dt = DateTime.Now;
                    Color roseAccent = Color.FromArgb(255, 232, 120, 152);
                    string time = s.Use24HourClock ? dt.ToString("HH:mm") : dt.ToString("h:mm");
                    r.DrawTextStr(time, new RectangleF(t.X + 10, t.Y + 4, 84, 28), 21.0f, true, theme.TextPrimary);
                    if (!s.Use24HourClock)
                        r.DrawTextStr(dt.ToString("tt").ToUpperInvariant(), new RectangleF(t.X + 78, t.Y + 13, 30, 14), 9.0f, false, theme.TextMuted);
                    r.DrawTextStr(dt.ToString("ddd").ToUpperInvariant(), new RectangleF(t.Right - 42, t.Y + 8, 32, 14), 9.6f, true, roseAccent, hAlign: StringAlignment.Far);
                    r.DrawLucideIcon("globe", t.X + 16, t.Bottom - 14, 11.5f, theme.TextMuted);
                    string worldCity = string.IsNullOrWhiteSpace(s.WorldClockCity) ? "London" : s.WorldClockCity;
                    DateTime worldDt = DateTime.UtcNow.AddHours(s.WorldClockOffsetHours);
                    string worldTime = s.Use24HourClock ? worldDt.ToString("HH:mm") : worldDt.ToString("h:mm tt");
                    int diffH = (int)Math.Round((worldDt - dt).TotalHours);
                    string offsetStr = diffH >= 0 ? $"+{diffH}h" : $"{diffH}h";
                    r.DrawTextStr(worldCity, new RectangleF(t.X + 26, t.Bottom - 22, 62, 16), 9.8f, false, theme.TextPrimary);
                    r.DrawTextStr($"{worldTime} {offsetStr}", new RectangleF(t.Right - 96, t.Bottom - 22, 86, 16), 9.2f, false, theme.TextMuted, hAlign: StringAlignment.Far);
                    break;
                }

                case "stocks":
                {
                    StockQuotes.Refresh(state.Settings.StockSymbols, state);
                    r.DrawTextStr("STOCKS", new RectangleF(t.X + 12, t.Y + 6, t.Width - 24, 12), 8.0f, true, theme.TextMuted, mono: true);
                    string sym = (state.Settings.StockSymbols != null && state.Settings.StockSymbols.Count > 0)
                        ? (state.Settings.StockSymbols[0] ?? "").Trim().ToUpperInvariant() : "";
                    if (sym.Length == 0)
                    {
                        r.DrawTextStr("Add a symbol in Settings", new RectangleF(t.X + 12, t.Y + 24, t.Width - 24, 18), 9.6f, false, theme.TextMuted);
                        break;
                    }
                    StockQuotes.TryGet(sym, out StockQuote sq);
                    string sPrice = StockQuotes.FormatPrice(sq);
                    string sChange = StockQuotes.FormatChange(sq);
                    Color sChCol = sq != null && sq.Valid && sq.ChangePercent < 0
                        ? Color.FromArgb(255, 255, 105, 97) : Color.FromArgb(255, 120, 220, 150);
                    r.DrawTextStr(sym, new RectangleF(t.X + 12, t.Y + 18, t.Width * 0.5f - 12, 16), 9.6f, true, theme.TextMuted, mono: true);
                    r.DrawTextStr(sPrice, new RectangleF(t.X + 12, t.Y + 34, t.Width - 24, 22), 14.0f, true, theme.TextPrimary, mono: true);
                    if (sChange.Length > 0)
                    {
                        float chY = t.Height >= 90.0f ? t.Y + 56.0f : t.Y + 18.0f;
                        float chX = t.Height >= 90.0f ? t.X + 12.0f : t.Right - 96.0f;
                        float chW = t.Height >= 90.0f ? t.Width - 24.0f : 84.0f;
                        r.DrawTextStr(sChange, new RectangleF(chX, chY, chW, 18), 9.2f, true, sChCol, mono: true,
                            hAlign: t.Height >= 90.0f ? StringAlignment.Near : StringAlignment.Far);
                    }

                    // Small trend line of today's prices, drawn from the real quote points.
                    if (sq != null && sq.Valid && sq.Spark != null && sq.Spark.Count >= 2)
                    {
                        double lo = double.MaxValue, hi = double.MinValue;
                        foreach (double v in sq.Spark) { if (v < lo) lo = v; if (v > hi) hi = v; }
                        double span = Math.Max(0.0001, hi - lo);
                        float lx = t.Right - 44.0f, lw = 34.0f;
                        float ly = t.Y + 20.0f, lh = 16.0f;
                        float px = 0, py = 0;
                        for (int i = 0; i < sq.Spark.Count; ++i)
                        {
                            float nx = lx + lw * i / Math.Max(1, sq.Spark.Count - 1);
                            float ny = ly + lh - (float)((sq.Spark[i] - lo) / span) * lh;
                            if (i > 0) r.DrawLine(px, py, nx, ny, sChCol, 1.2f);
                            px = nx; py = ny;
                        }
                    }
                    break;
                }

                case "todo":
                {
                    int pending = 0;
                    foreach (var td in state.TodoList) if (!td.Done) pending++;
                    r.DrawTextStr("To do", new RectangleF(t.X + 12, t.Y + 6, 48, 17), 11.4f, true, theme.TextPrimary);
                    if (pending > 0)
                        r.DrawTextStr(pending.ToString(), new RectangleF(t.X + 56, t.Y + 7, 24, 16), 10.6f, false, theme.TextMuted);
                    float plusCx = t.Right - 18, plusCy = t.Y + 15;
                    r.FillCircle(plusCx, plusCy, 10.0f, Color.FromArgb(30, 255, 255, 255));
                    r.DrawLucideIcon("plus", plusCx, plusCy, 10.5f, theme.TextPrimary);
                    r.AddHitRegion("w-todo-add", new RectangleF(plusCx - 12, plusCy - 12, 24, 24), () =>
                    {
                        string task = TextPromptForm.Ask("New task", "Add a to-do item:", "");
                        if (!string.IsNullOrWhiteSpace(task))
                        {
                            state.TodoList.Add(new TodoItem { Text = task.Trim(), Done = false });
                            ConfigManager.FlushPersistentCollectionsIfChanged(state);
                        }
                    });

                    int rowCount = Math.Min(2, state.TodoList.Count);
                    if (rowCount == 0)
                        r.DrawTextStr("Nothing to do. + adds one.", new RectangleF(t.X + 12, t.Y + 28, t.Width - 24, 18), 9.6f, false, theme.TextFaint);
                    for (int i = 0; i < rowCount; ++i)
                    {
                        TodoItem todo = state.TodoList[i];
                        float ty = t.Y + 26 + i * 17;
                        if (todo.Done)
                        {
                            r.FillCircle(t.X + 18, ty + 6, 5.2f, theme.Accent);
                            r.DrawLucideIcon("check", t.X + 18, ty + 6, 7.5f, ThemeSpec.AdaptiveInkForBackground(theme.Accent), 1.8f);
                        }
                        else
                        {
                            r.DrawCircle(t.X + 18, ty + 6, 5.0f, Color.FromArgb(128, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.2f);
                        }
                        r.DrawTextStr(todo.Text, new RectangleF(t.X + 28, ty - 2, t.Width - 36, 16), 10.0f, false, theme.TextPrimary);
                        int capT = i;
                        r.AddHitRegion($"w-todo-{i}", new RectangleF(t.X + 10, ty - 3, t.Width - 20, 18), () => state.TodoList[capT].Done = !state.TodoList[capT].Done);
                    }
                    break;
                }

                case "photos":
                {
                    r.DrawLucideIcon("image", t.X + 26, t.Y + t.Height * 0.5f, 18.0f, theme.TextMuted);
                    r.DrawTextStr("Photos", new RectangleF(t.X + 44, t.Y + 14, t.Width - 52, 18), 11.0f, true, theme.TextPrimary);
                    r.DrawTextStr("Local gallery", new RectangleF(t.X + 44, t.Y + 32, t.Width - 52, 16), 9.0f, false, theme.TextMuted);
                    break;
                }

                case "friends":
                {
                    OnlineFriendsService.RefreshIfStale(state);
                    int cnt = state.OnlineFriends.Friends.Count;
                    r.FillCircle(t.X + 18, t.Y + 20, 4.5f, cnt > 0 ? Color.FromArgb(255, 48, 209, 88) : theme.TextMuted);
                    r.DrawTextStr($"Friends · {cnt}", new RectangleF(t.X + 28, t.Y + 11, t.Width - 36, 18), 10.6f, true, theme.TextPrimary);
                    if (cnt > 0)
                    {
                        var f0 = state.OnlineFriends.Friends[0];
                        string line = string.IsNullOrWhiteSpace(f0.Activity) ? $"{f0.Name} · {f0.Platform}" : $"{f0.Name} · {f0.Activity}";
                        r.DrawTextStr(line, new RectangleF(t.X + 14, t.Y + 33, t.Width - 24, 16), 9.0f, false, theme.TextMuted);
                    }
                    else
                    {
                        string why = string.IsNullOrWhiteSpace(state.OnlineFriends.StatusNote)
                            ? "Discord · Xbox · Steam" : state.OnlineFriends.StatusNote;
                        r.DrawTextStr(why, new RectangleF(t.X + 14, t.Y + 33, t.Width - 24, 16), 9.0f, false, theme.TextMuted);
                    }
                    break;
                }

                case "batteries":
                {
                    var bats = DesktopWidgetForm.GetCachedBatteries();
                    if (bats.Count == 0 && !WindowsSystemHooks.HasBattery)
                    {
                        r.DrawLucideIcon("battery", t.X + 20, t.Y + 34, 15.0f, theme.TextMuted);
                        r.DrawTextStr("No batteries detected",
                            new RectangleF(t.X + 35, t.Y + 21, t.Width - 46, 18), 9.6f, false, theme.TextMuted);
                        r.DrawTextStr("Pair a mouse or controller.",
                            new RectangleF(t.X + 35, t.Y + 38, t.Width - 46, 15), 8.2f, false, theme.TextFaint);
                        break;
                    }
                    if (bats.Count == 0 && WindowsSystemHooks.HasBattery)
                    {
                        int pct = Math.Clamp(state.Telemetry.BatteryPercent, 0, 100);
                        bats.Add(("Laptop battery", pct, false, pct >= 0));
                    }
                    int showB = Math.Min(2, bats.Count);
                    float by = t.Y + (showB == 1 ? 24.0f : 14.0f);
                    for (int bi = 0; bi < showB; bi++)
                    {
                        var b = bats[bi];
                        string bName = b.Name.Length > 14 ? b.Name.Substring(0, 13) + "\u2026" : b.Name;
                        r.DrawLucideIcon("battery", t.X + 16, by + 9, 13.0f, theme.TextMuted);
                        r.DrawTextStr(bName, new RectangleF(t.X + 28, by, t.Width - 82, 18), 9.6f, false, theme.TextPrimary);
                        Color bCol = b.Percent <= 20 ? Color.FromArgb(255, 255, 69, 58) : Color.FromArgb(255, 42, 209, 91);
                        r.DrawTextStr(b.HasPercent ? $"{b.Percent}%" : "\u2014",
                            new RectangleF(t.Right - 52, by, 42, 18), 9.6f, true, bCol, mono: true, hAlign: StringAlignment.Far);
                        by += 26.0f;
                    }
                    break;
                }

                case "minimalclock":
                {
                    DateTime now = DateTime.Now;
                    string timeStr = s.Use24HourClock
                        ? now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                        : now.ToString("h:mm", System.Globalization.CultureInfo.InvariantCulture);
                    string dateStr = now.ToString("ddd, MMM d", System.Globalization.CultureInfo.InvariantCulture);
                    r.DrawTextStr(timeStr, new RectangleF(t.X + 10, t.Y + 6, t.Width - 20, t.Height * 0.58f),
                        Math.Clamp(t.Height * 0.40f, 18.0f, 28.0f), true, theme.TextPrimary, hAlign: StringAlignment.Center);
                    r.DrawTextStr(dateStr, new RectangleF(t.X + 10, t.Y + t.Height * 0.62f, t.Width - 20, 18.0f),
                        9.4f, false, theme.TextMuted, hAlign: StringAlignment.Center);
                    break;
                }

                case "vinylplayer":
                {
                    var m = state.Media;
                    float discSz = Math.Clamp(t.Height - 18.0f, 36.0f, 52.0f);
                    float dcx = t.X + 12.0f + discSz * 0.5f;
                    float dcy = t.Y + t.Height * 0.5f;
                    float rad = discSz * 0.5f;
                    r.FillCircle(dcx, dcy, rad, Color.FromArgb(240, 16, 16, 20));
                    r.DrawCircle(dcx, dcy, rad * 0.78f, Color.FromArgb(36, 255, 255, 255), 0.9f);
                    r.FillCircle(dcx, dcy, rad * 0.38f, theme.Accent);
                    r.FillCircle(dcx, dcy, 2.2f, Color.FromArgb(240, 14, 14, 18));

                    float tx = dcx + rad + 10.0f;
                    float tw = Math.Max(40.0f, t.Right - tx - 10.0f);
                    string title = m.HasSession && !string.IsNullOrWhiteSpace(m.Title) ? m.Title : "Nothing playing";
                    string artist = m.HasSession && !string.IsNullOrWhiteSpace(m.Artist) ? m.Artist : "Play music to spin";
                    r.DrawTextStr(title, new RectangleF(tx, t.Y + 12, tw, 18), 10.2f, true, theme.TextPrimary);
                    r.DrawTextStr(artist, new RectangleF(tx, t.Y + 29, tw, 15), 8.6f, false, theme.TextMuted);
                    var pBtn = new RectangleF(tx, t.Bottom - 23, 48, 17);
                    r.FillRoundedRect(pBtn, 8.5f, Color.FromArgb(34, 255, 255, 255));
                    r.DrawTextStr(m.IsPlaying ? "Pause" : "Play", pBtn, 8.4f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                    r.AddHitRegion("island-vinyl-play", pBtn, () => WindowsSystemHooks.MediaTogglePlayPause(state));
                    break;
                }

                case "albumcard":
                {
                    var m = state.Media;
                    var artRect = new RectangleF(t.X + 8.0f, t.Y + 8.0f, t.Height - 16.0f, t.Height - 16.0f);
                    using (var clip = RoundedRectPath(artRect, 8.0f))
                    {
                        Region prevC = r.G.Clip;
                        r.G.SetClip(clip, CombineMode.Intersect);
                        if (m.HasSession && m.AlbumArt != null)
                        {
                            try { r.G.DrawImage(m.AlbumArt, artRect); } catch { }
                        }
                        else
                        {
                            r.FillRoundedRect(artRect, 8.0f, Color.FromArgb(44, theme.Accent.R, theme.Accent.G, theme.Accent.B));
                            r.DrawLucideIcon("music", artRect.X + artRect.Width * 0.5f, artRect.Y + artRect.Height * 0.5f, 16.0f, theme.TextMuted);
                        }
                        r.G.Clip = prevC;
                    }
                    float tx = artRect.Right + 10.0f;
                    float tw = Math.Max(40.0f, t.Right - tx - 10.0f);
                    string title = m.HasSession && !string.IsNullOrWhiteSpace(m.Title) ? m.Title : "Album Cover";
                    string artist = m.HasSession && !string.IsNullOrWhiteSpace(m.Artist) ? m.Artist : "No active track";
                    r.DrawTextStr(title, new RectangleF(tx, t.Y + 14, tw, 18), 10.2f, true, theme.TextPrimary);
                    r.DrawTextStr(artist, new RectangleF(tx, t.Y + 32, tw, 15), 8.6f, false, theme.TextMuted);
                    break;
                }

                case "lyricscard":
                {
                    var m = state.Media;
                    r.DrawTextStr("LIVE LYRICS", new RectangleF(t.X + 12, t.Y + 7, t.Width - 24, 13), 7.8f, true, theme.Accent);
                    string line = "Waiting for music\u2026";
                    if (m.Lyrics != null && m.Lyrics.Count > 0)
                    {
                        int idx = Math.Clamp(m.ActiveLyricIndex, 0, m.Lyrics.Count - 1);
                        line = m.Lyrics[idx].Text ?? "";
                    }
                    else if (m.LyricsFetching)
                    {
                        line = "Fetching lyrics\u2026";
                    }
                    else if (m.HasSession)
                    {
                        line = string.IsNullOrWhiteSpace(m.Title) ? "No synced lyrics" : m.Title;
                    }
                    r.DrawTextStr(line, new RectangleF(t.X + 12, t.Y + 23, t.Width - 24, t.Height - 30),
                        9.6f, true, theme.TextPrimary, noWrap: false);
                    break;
                }

                case "netspeed":
                {
                    float down = state.Telemetry.NetDownKbps;
                    float up = state.Telemetry.NetUpKbps;
                    Color dlCol = Color.FromArgb(255, 48, 209, 88);
                    Color ulCol = Color.FromArgb(255, 88, 166, 255);
                    bool tall = t.Height >= 110.0f;
                    float pad = tall ? 14.0f : 12.0f;
                    r.FillCircle(t.X + pad + 3.5f, t.Y + 13.0f, 3.2f, down > 1.0f || up > 1.0f ? dlCol : theme.TextMuted);
                    r.DrawTextStr("NETWORK SPEED", new RectangleF(t.X + pad + 11.0f, t.Y + 6.0f, t.Width - pad * 2.0f, 14.0f), tall ? 9.0f : 8.0f, true, theme.TextMuted, mono: true);

                    float gap = tall ? 10.0f : 6.0f;
                    float pillW = Math.Max(46.0f, (t.Width - pad * 2.0f - gap) * 0.5f);
                    float py = t.Y + (tall ? 28.0f : 24.0f);
                    float ph = tall ? Math.Max(58.0f, t.Height - 44.0f) : Math.Clamp(t.Height - 34.0f, 32.0f, 46.0f);
                    float numSz = tall ? 18.0f : 10.4f;
                    float lblSz = tall ? 9.2f : 7.2f;

                    var dlR = new RectangleF(t.X + pad, py, pillW, ph);
                    r.FillRoundedRect(dlR, tall ? 12.0f : 8.5f, Color.FromArgb(34, dlCol.R, dlCol.G, dlCol.B));
                    r.DrawRoundedRect(dlR, tall ? 12.0f : 8.5f, Color.FromArgb(66, dlCol.R, dlCol.G, dlCol.B), 1.0f);
                    r.DrawTextStr("\u2193 DOWNLOAD", new RectangleF(dlR.X + 10.0f, dlR.Y + (tall ? 10.0f : 4.0f), dlR.Width - 16.0f, 16.0f), lblSz, true, dlCol);
                    r.DrawTextStr(FormatRateText(down), new RectangleF(dlR.X + 10.0f, dlR.Y + (tall ? 28.0f : 16.0f), dlR.Width - 16.0f, tall ? 28.0f : 18.0f), numSz, true, theme.TextPrimary, mono: true);

                    var ulR = new RectangleF(dlR.Right + gap, py, pillW, ph);
                    r.FillRoundedRect(ulR, tall ? 12.0f : 8.5f, Color.FromArgb(34, ulCol.R, ulCol.G, ulCol.B));
                    r.DrawRoundedRect(ulR, tall ? 12.0f : 8.5f, Color.FromArgb(66, ulCol.R, ulCol.G, ulCol.B), 1.0f);
                    r.DrawTextStr("\u2191 UPLOAD", new RectangleF(ulR.X + 10.0f, ulR.Y + (tall ? 10.0f : 4.0f), ulR.Width - 16.0f, 16.0f), lblSz, true, ulCol);
                    r.DrawTextStr(FormatRateText(up), new RectangleF(ulR.X + 10.0f, ulR.Y + (tall ? 28.0f : 16.0f), ulR.Width - 16.0f, tall ? 28.0f : 18.0f), numSz, true, theme.TextPrimary, mono: true);
                    break;
                }

                case "countdown":
                {
                    DateTime now = DateTime.Now;
                    string label = "Next weekend";
                    DateTime target = now.Date.AddDays(((int)DayOfWeek.Saturday - (int)now.DayOfWeek + 7) % 7);
                    if (target <= now) target = target.AddDays(7);
                    long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    ReminderItem nextRem = null;
                    foreach (var rem in state.Reminders)
                    {
                        if (!rem.Completed && rem.DueTimestampMs > nowUnix &&
                            (nextRem == null || rem.DueTimestampMs < nextRem.DueTimestampMs))
                            nextRem = rem;
                    }
                    if (nextRem != null)
                    {
                        label = string.IsNullOrWhiteSpace(nextRem.Title) ? "Reminder" : nextRem.Title;
                        target = DateTimeOffset.FromUnixTimeMilliseconds(nextRem.DueTimestampMs).LocalDateTime;
                    }
                    TimeSpan left = target > now ? (target - now) : TimeSpan.Zero;
                    r.DrawTextStr("COUNTDOWN", new RectangleF(t.X + 12, t.Y + 7, t.Width - 24, 13), 8.0f, true, theme.Accent);
                    r.DrawTextStr(left.Days > 0 ? $"{left.Days}d {left.Hours:D2}h {left.Minutes:D2}m" : $"{left.Hours:D2}h {left.Minutes:D2}m {left.Seconds:D2}s",
                        new RectangleF(t.X + 12, t.Y + 23, t.Width - 24, 24), 15.0f, true, theme.TextPrimary, mono: true);
                    r.DrawTextStr(label, new RectangleF(t.X + 12, t.Y + 47, t.Width - 24, 16), 8.6f, false, theme.TextMuted);
                    break;
                }

                case "analogclock":
                {
                    DateTime now = DateTime.Now;
                    float cx = t.X + t.Width * 0.5f;
                    float cy = t.Y + t.Height * 0.5f;
                    float rad = Math.Min(t.Width, t.Height) * 0.42f;
                    r.DrawCircle(cx, cy, rad, Color.FromArgb(80, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.2f);
                    for (int i = 0; i < 12; ++i)
                    {
                        double a = i * Math.PI / 6.0 - Math.PI / 2.0;
                        float inner = i % 3 == 0 ? rad * 0.80f : rad * 0.88f;
                        r.DrawLine(cx + (float)Math.Cos(a) * inner, cy + (float)Math.Sin(a) * inner,
                                   cx + (float)Math.Cos(a) * rad * 0.95f, cy + (float)Math.Sin(a) * rad * 0.95f,
                                   i % 3 == 0 ? theme.TextPrimary : theme.TextMuted, i % 3 == 0 ? 1.8f : 0.9f);
                    }
                    double hourA = ((now.Hour % 12) + now.Minute / 60.0) * Math.PI / 6.0 - Math.PI / 2.0;
                    double minA = (now.Minute + now.Second / 60.0) * Math.PI / 30.0 - Math.PI / 2.0;
                    double secA = (now.Second + now.Millisecond / 1000.0) * Math.PI / 30.0 - Math.PI / 2.0;
                    r.DrawLine(cx, cy, cx + (float)Math.Cos(hourA) * rad * 0.50f, cy + (float)Math.Sin(hourA) * rad * 0.50f, theme.TextPrimary, 3.4f);
                    r.DrawLine(cx, cy, cx + (float)Math.Cos(minA) * rad * 0.72f, cy + (float)Math.Sin(minA) * rad * 0.72f, theme.TextPrimary, 2.2f);
                    r.DrawLine(cx, cy, cx + (float)Math.Cos(secA) * rad * 0.82f, cy + (float)Math.Sin(secA) * rad * 0.82f,
                        Color.FromArgb(255, 255, 69, 58), 1.2f);
                    r.FillCircle(cx, cy, 2.6f, Color.FromArgb(255, 255, 69, 58));
                    break;
                }

                case "flipclock":
                {
                    DateTime now = DateTime.Now;
                    string clockText = state.Settings.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm tt");
                    r.DrawTextStr(clockText, new RectangleF(t.X + 12, t.Y + 16, t.Width - 24, 32), 24.0f, true, theme.TextPrimary, mono: true);
                    r.DrawTextStr(now.ToString("ddd, d MMM").ToUpperInvariant(),
                        new RectangleF(t.X + 12, t.Y + 47, t.Width - 24, 16), 8.6f, true, theme.TextMuted);
                    break;
                }

                case "nowplaying":
                {
                    string title = string.IsNullOrWhiteSpace(state.Media.Title) ? "Nothing playing" : state.Media.Title;
                    string artist = string.IsNullOrWhiteSpace(state.Media.Artist) ? "Open a player to start" : state.Media.Artist;
                    r.DrawLucideIcon(state.Media.IsPlaying ? "pause" : "play", t.X + 20, t.Y + 20, 12.0f, theme.Accent);
                    r.DrawTextStr(title, new RectangleF(t.X + 36, t.Y + 12, t.Width - 48, 19), 10.6f, true, theme.TextPrimary);
                    r.DrawTextStr(artist, new RectangleF(t.X + 36, t.Y + 31, t.Width - 48, 17), 8.8f, false, theme.TextMuted);
                    if (state.Media.HasSession && state.Media.DurationSec > 1.0)
                    {
                        float prog = Math.Clamp((float)(state.Media.PositionSec / state.Media.DurationSec), 0f, 1f);
                        var bar = new RectangleF(t.X + 12, t.Bottom - 12, t.Width - 24, 3);
                        r.FillRoundedRect(bar, 1.5f, Color.FromArgb(34, 255, 255, 255));
                        r.FillRoundedRect(new RectangleF(bar.X, bar.Y, Math.Max(2.0f, bar.Width * prog), bar.Height), 1.5f, theme.Accent);
                    }
                    break;
                }

                case "quote":
                {
                    string q = DesktopWidgetForm.CuratedQuotes[DateTime.Now.DayOfYear % DesktopWidgetForm.CuratedQuotes.Length];
                    r.DrawTextStr("\u201C", new RectangleF(t.X + 10, t.Y + 2, 20, 24), 20.0f, true, theme.Accent);
                    r.DrawTextStr(q, new RectangleF(t.X + 12, t.Y + 20, t.Width - 24, t.Height - 30),
                        10.2f, true, theme.TextPrimary, vAlign: StringAlignment.Center, noWrap: false);
                    break;
                }

                default:
                {
                    // Never fall back to a battery tile: a widget without its own content
                    // must not pretend to be a different widget.
                    r.DrawTextStr("Widget", new RectangleF(t.X + 12, t.Y + t.Height * 0.5f - 10, t.Width - 24, 20),
                        10.4f, true, theme.TextMuted, hAlign: StringAlignment.Center);
                    break;
                }
            }
        }

        // Same wording as the desktop Network widget, so the two never disagree.
        internal static string FormatRateText(float kbps)
        {
            // WindowsSystemHooks reports kilobits/sec (kbps) — match real speedtest Mbps / Kbps units.
            if (kbps >= 1_000_000.0f) return $"{kbps / 1_000_000.0f:0.00} Gbps";
            if (kbps >= 1000.0f) return $"{kbps / 1000.0f:0.0} Mbps";
            if (kbps <= 0.01f) return "0 Kbps";
            return $"{kbps:0} Kbps";
        }

        private static readonly float[] SparkBuf = new float[20];

        private static void DrawStatSparkRow(
            LiquidGlassRenderer r, string label, string series, string pctText, string tempText,
            float x, float y, float w, float norm01, Color lineCol, bool fillArea, ThemeSpec theme)
        {
            r.DrawTextStr(label, new RectangleF(x, y, 30, 14), 8.6f, false, theme.TextMuted, mono: true);
            float gx = x + 34.0f;
            float gw = Math.Max(30.0f, w - 100.0f);
            float gy = y + 11.0f;
            float gh = 9.0f;

            int samples = Math.Min(SparkBuf.Length, TelemetryHistory.Count);
            PointF[] pts;
            if (samples >= 2)
            {
                TelemetryHistory.Copy(series, SparkBuf);
                pts = new PointF[samples];
                for (int i = 0; i < samples; ++i)
                {
                    float frac = Math.Clamp(SparkBuf[i] / 100.0f, 0.03f, 1.0f);
                    float px = gx + gw * i / (samples - 1);
                    pts[i] = new PointF(px, gy - frac * gh);
                }
            }
            else
            {
                float peakY = gy - Math.Clamp(norm01, 0.05f, 1.0f) * gh;
                pts = new[] { new PointF(gx, peakY), new PointF(gx + gw, peakY) };
            }

            if (fillArea && pts.Length >= 2)
            {
                var poly = new PointF[pts.Length + 2];
                poly[0] = new PointF(gx, gy + 1);
                Array.Copy(pts, 0, poly, 1, pts.Length);
                poly[^1] = new PointF(gx + gw, gy + 1);
                using var fillBrush = new SolidBrush(Color.FromArgb(54, lineCol.R, lineCol.G, lineCol.B));
                r.G.FillPolygon(fillBrush, poly);
            }
            using (var pen = new Pen(lineCol, 1.45f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                r.G.DrawLines(pen, pts);
            r.FillCircle(pts[^1].X, pts[^1].Y, 2.0f, lineCol);

            r.DrawTextStr(pctText, new RectangleF(x + w - 64, y, 34, 14), 8.8f, true, theme.TextPrimary, mono: true, hAlign: StringAlignment.Far);
            if (!string.IsNullOrEmpty(tempText))
                r.DrawTextStr(tempText, new RectangleF(x + w - 28, y, 28, 14), 8.8f, false, theme.TextMuted, mono: true, hAlign: StringAlignment.Far);
        }

        /// <summary>
        /// Always returns a high-contrast slider color for the Music tab: the user's Settings accent color
        /// (blue, orange, red, etc.) if chosen and bright enough, otherwise crisp White — never dark album art.
        /// </summary>
        private static Color ResolveMusicSliderColor(GlobalAppState state, ThemeSpec theme)
        {
            if (state.Settings.AccentColorArgb != 0)
            {
                Color c = Color.FromArgb(255, Color.FromArgb(state.Settings.AccentColorArgb));
                float lum = (0.2126f * c.R + 0.7152f * c.G + 0.0722f * c.B) / 255.0f;
                if (lum >= 0.26f) return c;
            }
            return Color.FromArgb(255, 248, 248, 250);
        }

        private static void RenderProgressBar(
            LiquidGlassRenderer r, GlobalAppState state,
            float barLeft, float barY, float barWidth, float progress01, ThemeSpec theme, float timeSec)
        {
            progress01 = Math.Clamp(progress01, 0.0f, 1.0f);
            var barBox = new RectangleF(barLeft, barY - 7.5f, barWidth, 15.0f);
            r.AddHitRegion("music-scrub", new RectangleF(barLeft, barY - 8.0f, barWidth, 16.0f), null,
                normX => state.Media.PositionSec = normX * Math.Max(1.0, state.Media.DurationSec));

            float head = barLeft + barWidth * progress01;
            float playT = Math.Clamp(state.PlaySpring.Value / 100.0f, 0.0f, 1.0f);
            bool playing = state.Media.IsPlaying;
            bool reduced = state.Settings.ReduceMotion;
            float sec = reduced ? 0.0f : timeSec;
            float hover = EaseHover(state, "music-bar", r.IsHovered(barBox, state.PointerDipX, state.PointerDipY));
            // Never let dark album art hide the slider: always use crisp White or the user's Settings accent color!
            Color strong = ResolveMusicSliderColor(state, theme);
            Color paper = theme.TextPrimary;
            Color white15 = Color.FromArgb(46, 255, 255, 255);

            switch (state.Settings.ProgressBar)
            {
                case OpenPixel.Core.ProgressBarStyle.Simple:
                {
                    float h = 4.0f + 4.0f * hover;
                    r.FillRoundedRect(new RectangleF(barLeft, barY - h * 0.5f, barWidth, h), h * 0.5f, white15);
                    if (progress01 > 0.0f)
                        r.FillRoundedRect(new RectangleF(barLeft, barY - h * 0.5f, Math.Max(h, head - barLeft), h), h * 0.5f, strong);
                    break;
                }
                case OpenPixel.Core.ProgressBarStyle.Pixels:
                {
                    float step = 4.5f, px = 3.0f;
                    int n = (int)MathF.Floor(barWidth / step) + 1, headK = -1, headStack = 1;
                    float hx = r.IsHovered(barBox, state.PointerDipX, state.PointerDipY) ? state.PointerDipX - barLeft : -1.0f;
                    for (int k = 0; k < n; ++k)
                    {
                        float x = barLeft + k * step, cx = x + px * 0.5f;
                        bool lit = cx <= head;
                        float near = hx >= 0.0f ? MathF.Exp(-MathF.Pow((cx - barLeft - hx) / 15.0f, 2.0f)) * hover : 0.0f;
                        int stack = 1 + (int)MathF.Round(near * 2.4f);
                        if (lit && cx + step > head) { headK = k; headStack = stack; continue; }
                        float lvl = lit
                            ? 0.62f + 0.38f * (0.5f + 0.5f * MathF.Sin(sec * 5.0f - k * 0.45f)) * playT + 0.2f * (1.0f - playT)
                            : 0.17f + near * 0.3f;
                        using var pxBrush = new SolidBrush(lit
                            ? Color.FromArgb((int)(Math.Min(1.0f, lvl) * 255 * r.Opacity), strong.R, strong.G, strong.B)
                            : Color.FromArgb((int)(Math.Min(1.0f, lvl) * 255 * r.Opacity), 255, 255, 255));
                        for (int p = 0; p < stack; ++p)
                            r.G.FillRectangle(pxBrush, x, barY + px * 0.5f - px - p * (px + 1.5f), px, px);
                    }
                    if (headK >= 0)
                    {
                        float hx2 = barLeft + headK * step - 0.5f;
                        using var headBrush = new SolidBrush(Color.FromArgb((int)(255 * r.Opacity), paper.R, paper.G, paper.B));
                        for (int q = 0; q < headStack; ++q)
                            r.G.FillRectangle(headBrush, hx2, barY + 2.0f - 4.0f - q * 4.5f, 4.0f, 4.0f);
                    }
                    break;
                }
                case OpenPixel.Core.ProgressBarStyle.Comet:
                {
                    float ch = 3.0f + 3.0f * hover;
                    r.FillRoundedRect(new RectangleF(barLeft, barY - ch * 0.5f, barWidth, ch), ch * 0.5f, Color.FromArgb(31, 255, 255, 255));
                    if (head > barLeft + 1.0f)
                    {
                        using var grad = new LinearGradientBrush(new RectangleF(barLeft, barY - ch * 0.5f, Math.Max(1.0f, head - barLeft), ch),
                            Color.FromArgb(20, strong.R, strong.G, strong.B), strong, 0f);
                        grad.InterpolationColors = new ColorBlend
                        {
                            Colors = new[] { Color.FromArgb(20, strong.R, strong.G, strong.B),
                                             Color.FromArgb(143, strong.R, strong.G, strong.B), strong },
                            Positions = new[] { 0.0f, 0.75f, 1.0f }
                        };
                        using var cometPath = RoundedRectPath(new RectangleF(barLeft, barY - ch * 0.5f, head - barLeft, ch), ch * 0.5f);
                        r.G.FillPath(grad, cometPath);
                    }
                    float beat = reduced ? 0.0f : MathF.Pow(MathF.Max(0.0f, MathF.Sin(sec * MathF.PI * 2.0f)), 10.0f) * playT;
                    using var headBrush = new SolidBrush(paper);
                    r.G.FillEllipse(headBrush, head - (3.4f + 1.6f * hover) * (1.0f + 0.3f * beat),
                        barY - (3.4f + 1.6f * hover) * (1.0f + 0.3f * beat),
                        (3.4f + 1.6f * hover) * (1.0f + 0.3f * beat) * 2.0f,
                        (3.4f + 1.6f * hover) * (1.0f + 0.3f * beat) * 2.0f);
                    break;
                }
                case OpenPixel.Core.ProgressBarStyle.SongShape:
                {
                    float[] bars = SongShapeBars(state.Media.HasSession ? state.Media.Title : "OpenPixel");
                    int cnt = bars.Length;
                    float st = barWidth / cnt, bw = Math.Max(1.6f, st - 1.4f);
                    float reach = r.IsHovered(barBox, state.PointerDipX, state.PointerDipY) ? state.PointerDipX : -1.0f;
                    for (int b = 0; b < cnt; ++b)
                    {
                        float bcx = barLeft + b * st + bw * 0.5f;
                        float bounce = reduced ? 0.0f
                            : Math.Max(0.0f, 1.0f - MathF.Abs(bcx - head) / 9.0f) * 0.4f * MathF.Abs(MathF.Sin(sec * 9.0f + b)) * playT;
                        float bh = Math.Max(2.2f, (bars[b] + bounce) * (12.0f + 4.0f * hover));
                        Color col = bcx <= head ? strong
                            : (bcx <= reach ? Color.FromArgb(112, strong.R, strong.G, strong.B) : Color.FromArgb(56, 255, 255, 255));
                        r.FillRoundedRect(new RectangleF(barLeft + b * st, barY - bh * 0.5f, bw, bh), bw * 0.5f, col);
                    }
                    break;
                }
                case OpenPixel.Core.ProgressBarStyle.Hearts:
                {
                    int n2 = Math.Max(2, (int)MathF.Floor(barWidth / 11.0f));
                    float gap = barWidth / (n2 - 1);
                    int hi = (int)MathF.Round(progress01 * (n2 - 1));
                    for (int j = 0; j < n2; ++j)
                    {
                        float hx = barLeft + j * gap;
                        if (j == hi)
                        {
                            float bt = 1.0f + 0.18f * MathF.Max(0.0f, MathF.Sin(sec * 7.5f)) * playT;
                            r.DrawLucideIcon("heart-filled", hx, barY, (7.5f + 3.0f) * bt, paper);
                            continue;
                        }
                        bool played = j < hi;
                        if (played)
                            r.DrawLucideIcon("heart-filled", hx, barY + MathF.Sin(sec * 4.0f - j * 0.5f) * 1.4f * playT, 7.5f, strong);
                        else
                            r.DrawLucideIcon("heart", hx, barY, 7.5f, white15);
                    }
                    break;
                }
                default:
                {
                    float lw = 2.6f + 1.4f * hover, amp = 2.8f * playT;
                    using var pen = new Pen(strong, lw) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                    if (head + 7.0f < barLeft + barWidth)
                    {
                        using var tailPen = new Pen(Color.FromArgb(46, paper.R, paper.G, paper.B), lw)
                        { StartCap = LineCap.Round, EndCap = LineCap.Round };
                        r.G.DrawLine(tailPen, head + 7.0f, barY, barLeft + barWidth, barY);
                    }
                    if (head > barLeft + 1.0f)
                    {
                        var pts = new List<PointF>();
                        for (float wx = barLeft; wx <= head; wx += 0.75f)
                        {
                            float tp = Math.Min(1.0f, (head - wx) / 10.0f);
                            float wy = barY + MathF.Sin((wx - barLeft) / 20.0f * MathF.PI * 2.0f - sec * 4.4f) * amp * tp;
                            pts.Add(new PointF(wx, wy));
                        }
                        if (pts.Count > 1) r.G.DrawLines(pen, pts.ToArray());
                    }
                    float hh = 11.0f + 3.0f * hover, hw = 3.4f + hover;
                    r.FillRoundedRect(new RectangleF(head - hw * 0.5f, barY - hh * 0.5f, hw, hh), 2.0f, paper);
                    break;
                }
            }
        }

        // The demo's play/pause glyph morph and its solid skip triangles.
        private static readonly float[][][] PauseGlyph =
        {
            new[] { new[] { 6.0f, 4.5f }, new[] { 10.5f, 4.5f }, new[] { 10.5f, 19.5f }, new[] { 6.0f, 19.5f } },
            new[] { new[] { 13.5f, 4.5f }, new[] { 18.0f, 4.5f }, new[] { 18.0f, 19.5f }, new[] { 13.5f, 19.5f } }
        };
        private static readonly float[][][] PlayGlyph =
        {
            new[] { new[] { 6.5f, 3.8f }, new[] { 13.0f, 7.9f }, new[] { 13.0f, 16.1f }, new[] { 6.5f, 20.2f } },
            new[] { new[] { 13.0f, 7.9f }, new[] { 20.0f, 12.0f }, new[] { 20.0f, 12.0f }, new[] { 13.0f, 16.1f } }
        };

        private static void DrawPlayPauseGlyph(LiquidGlassRenderer r, float cx, float cy, float size, Color color, float morph01)
        {
            float e = morph01 * morph01 * (3.0f - 2.0f * morph01), k = size / 24.0f;
            using var path = new GraphicsPath();
            for (int sh = 0; sh < 2; ++sh)
            {
                for (int i = 0; i < 4; ++i)
                {
                    float px = PauseGlyph[sh][i][0], py = PauseGlyph[sh][i][1];
                    float qx = PlayGlyph[sh][i][0], qy = PlayGlyph[sh][i][1];
                    float x = cx + (px + (qx - px) * e - 12.0f) * k;
                    float y = cy + (py + (qy - py) * e - 12.0f) * k;
                    if (i == 0) { path.StartFigure(); path.AddLine(x, y, x, y); }
                    else path.AddLine(path.GetLastPoint(), new PointF(x, y));
                }
                path.CloseFigure();
            }
            using var brush = new SolidBrush(color);
            using var pen = new Pen(color, 1.2f * k) { LineJoin = LineJoin.Round };
            r.G.FillPath(brush, path);
            r.G.DrawPath(pen, path);
        }

        private static void DrawSolidSkip(LiquidGlassRenderer r, float cx, float cy, float size, Color color, bool back)
        {
            float k = size / 24.0f;
            using var brush = new SolidBrush(color);
            using var pen = new Pen(color, 1.2f * k) { LineJoin = LineJoin.Round };
            float ox = cx - size * 0.5f, oy = cy - size * 0.5f;
            var a = back
                ? new[] { new PointF(11, 12), new PointF(20, 5.5f), new PointF(20, 18.5f) }
                : new[] { new PointF(13, 12), new PointF(4, 5.5f), new PointF(4, 18.5f) };
            var b = back
                ? new[] { new PointF(2.5f, 12), new PointF(11, 5.5f), new PointF(11, 18.5f) }
                : new[] { new PointF(21.5f, 12), new PointF(13, 5.5f), new PointF(13, 18.5f) };
            foreach (var tri in new[] { a, b })
            {
                var pts = new PointF[3];
                for (int i = 0; i < 3; ++i) pts[i] = new PointF(ox + tri[i].X * k, oy + tri[i].Y * k);
                r.G.FillPolygon(brush, pts);
                r.G.DrawPolygon(pen, pts);
            }
        }

        private static GraphicsPath RoundedRectPath(RectangleF rect, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Max(0.1f, Math.Min(radius, Math.Min(rect.Width, rect.Height) * 0.5f)) * 2.0f;
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static float[] SongShapeBars(string seed)
        {
            uint x = 7;
            foreach (char ch in seed) x = (uint)((int)x * 31 + ch);
            Func<float> next = () =>
            {
                x = (uint)((int)x * 1664525 + 1013904223);
                return x / 4294967296.0f;
            };
            var bars = new float[96];
            float v = 0.5f;
            for (int k = 0; k < 96; ++k)
            {
                v = Math.Min(1.0f, Math.Max(0.15f, v + (next() - 0.5f) * 0.45f));
                float env = Math.Min(1.0f, Math.Min((k + 2) / 10.0f, (96 - k) / 8.0f + 0.2f));
                bars[k] = Math.Max(0.14f, v * (0.6f + 0.4f * next()) * env);
            }
            return bars;
        }
    }
}
