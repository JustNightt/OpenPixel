package com.openpixel.deck.ui;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.res.Configuration;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Color;
import android.graphics.Outline;
import android.graphics.drawable.GradientDrawable;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.util.Base64;
import android.view.Gravity;
import android.view.View;
import android.view.ViewOutlineProvider;
import android.view.inputmethod.EditorInfo;
import android.widget.Button;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.GridLayout;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import com.openpixel.deck.network.WakeOnLanSender;
import com.openpixel.deck.security.PinnedDeckClient;
import com.openpixel.deck.security.SecurePairingStore;
import com.openpixel.deck.service.DeckMediaNotificationService;
import com.openpixel.deck.service.OtpNotificationListenerService;
import com.openpixel.deck.update.ApkAutoUpdater;

import java.io.File;

import java.net.URLEncoder;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * OpenPixel Deck floating pill control surface for Android.
 * Tabs: Now, Pad, Apps, Modes (Game, Present, Movie, Work), and PC.
 */
public final class MainActivity extends Activity {
    private static final int REQ_PAIR = 2010;
    private static final int REQ_NOTIF = 2011;
    private static final int REQ_SMS = 2012;

    private static final int ACCENT_FALLBACK = Color.rgb(43, 228, 234);

    // Chrome roles, re-tinted whenever the surface switches between light and dark.
    private static final int ROLE_NEUTRAL = 0;
    private static final int ROLE_INVERSE = 1;
    private static final int ROLE_PRIMARY = 2;
    private static final int ROLE_DANGER = 3;
    private static final int ROLE_SELF = 4;

    private SecurePairingStore store;
    private PinnedDeckClient client;
    private ExecutorService pollExecutor;
    private ExecutorService cmdExecutor;
    private ExecutorService padUdpExecutor;
    private Handler uiHandler;

    // Coalesced zero-lag UDP trackpad state (impossible to backlog or drift)
    private final AtomicInteger pendingPadDx = new AtomicInteger(0);
    private final AtomicInteger pendingPadDy = new AtomicInteger(0);
    private final AtomicInteger pendingPadScroll = new AtomicInteger(0);
    private final AtomicBoolean padFlushScheduled = new AtomicBoolean(false);

    private int activeTab = 0;      // 0=Now, 1=Pad, 2=Apps, 3=Modes, 4=PC
    private int activeModeSub = 0;  // 0=Game, 1=Present, 2=Movie, 3=Work
    private long presentStartMs = 0L;
    private boolean presentingActive = false;

    private FrameLayout outerFrame;
    private View ambientBackdrop;
    private ImageView ambientArtBg;
    private AudioWaveBackgroundView audioWaveBg;
    private LinearLayout rootLayout;
    private LinearLayout topPillWrap;
    private LinearLayout topPill;
    private View topStatusDot;
    private TextView tvTopStatus, tvTopBadge, tvBannerNotice;
    private TextView tvUpdateBanner;
    private File stagedUpdateApk;
    private TextView tvMediaDur, tvPcHeading;
    private LinearLayout padKbRow;
    private LinearLayout modeSegContainer;
    private Button btnQuickPair;
    private FrameLayout contentHost;
    private LiquidBottomBarView bottomTabBar;
    private final List<LiquidGlassHelper.GlassContainer> glassCards = new ArrayList<>();
    private final List<IconButtonView> chromeButtons = new ArrayList<>();
    private LiquidStatCardView nowCardCpu, nowCardGpu, nowCardRam;
    private LinearLayout nowWidgetContent;
    private final IconButtonView[] nowWidgetBtns = new IconButtonView[3];
    private int activeNowWidget = 0; // 0=Clipboard, 1=Files, 2=To-Do
    private FrameLayout nowArtCard;
    private ImageView ivNowArt;
    private IconView ivNowIcon;
    private String lastArtB64 = "";
    private IconButtonView btnDeckFullscreen, btnAddSlotRef;
    private LinearLayout appsCardHeader, deckSplitRow, deckSidebar;
    private IconButtonView btnSideAudioMute, btnSideMicMute, btnSideTestAudio;
    private boolean deckFullscreen = false;
    private LinearLayout shelfListBox, clipListBox, todoListBox;
    private final Button[] gradientButtons = new Button[5];
    private String lastShelfClipSig = "";
    private LiquidToggleView swAudioWave, swSyncMusicColor;
    private String lastAppsSignature = "";
    private String lastThemeSignature = "";
    private String lastPairingSig = "";
    private String lastAmbientSig = "";
    private String lastArtCardSig = "";
    private int activeAccentColor = ACCENT_FALLBACK;
    private boolean glassSurface = true;

    // Now tab views
    private LinearLayout tabNow;
    private TextView tvMediaTitle, tvMediaArtist, tvMediaApp, tvMediaTime, tvVolLabel;
    private LiquidSliderView sbSeek, sbVolume;
    private IconButtonView btnPlayPause, btnMuteVol;
    private Button btnMuteMic;
    private boolean isSeekingMedia = false;
    private boolean isDraggingVolume = false;
    private long lastSeekSendMs = 0L;
    private long lastVolSendMs = 0L;

    // Pad tab views
    private LinearLayout tabPad;
    private PadCanvasView padCanvas;
    private final Button[] padSpeedBtns = new Button[4];
    private final Button[] scrollSpeedBtns = new Button[4];
    private EditText etPadType;

    // Apps tab views
    private LinearLayout tabApps;
    private GridLayout appsGrid;

    // Modes tab views
    private LinearLayout tabModes;
    private final Button[] modeSubBtns = new Button[4];
    private FrameLayout modeSubHost;
    private TextView tvRecTimer, tvPresentTimer;
    private IconButtonView btnGameRecord;

    // PC tab views
    private LinearLayout tabPc;
    private LiquidStatCardView cardCpu, cardGpu, cardRam;
    private HoldPowerButton btnSleep, btnRestart, btnShutdown;
    private TextView tvPairedSummary, tvPcTabNotice;
    private TextView tvOtpStatus;
    private TextView btnOtpEnable;
    private final Button[] lookButtons = new Button[4];
    private LiquidToggleView swTrailToggle, swHapticsToggle, swMediaNotif;

    private PinnedDeckClient.PcState lastState = new PinnedDeckClient.PcState();
    private boolean lightSurface = false;
    private volatile boolean deviceRevoked = false;

    private final Runnable pollRunnable = new Runnable() {
        @Override
        public void run() {
            if (store.isPaired() && !deviceRevoked) {
                pollExecutor.execute(() -> {
                    try {
                        PinnedDeckClient.PcState st = client.fetchState();
                        runOnUiThread(() -> applyStateToUi(st, true));
                    } catch (Exception ex) {
                        boolean is401 = (ex instanceof SecurityException)
                                && ex.getMessage() != null
                                && ex.getMessage().contains("HTTP 401");
                        if (is401) {
                            deviceRevoked = true;
                            runOnUiThread(() -> {
                                DeckMediaNotificationService.stopService(MainActivity.this);
                                applyDisconnectedState("Device removed on PC — tap Pair PC to re-pair.");
                            });
                        } else {
                            runOnUiThread(() -> applyDisconnectedState(ex.getMessage()));
                        }
                    }
                });
                uiHandler.postDelayed(this, 1000L);
            } else if (!store.isPaired()) {
                applyDisconnectedState("Not paired yet — tap Pair PC");
            }
        }
    };

    /**
     * Sends one coalesced pointer packet per flush instead of holding a thread in a
     * sleep loop; if more movement arrived while that packet was in flight, a short
     * follow-up flush picks it up.
     */
    private void schedulePadFlush() {
        if (!store.isPaired()) return;
        if (!padFlushScheduled.compareAndSet(false, true)) return;
        padUdpExecutor.execute(() -> {
            int dx = pendingPadDx.getAndSet(0);
            int dy = pendingPadDy.getAndSet(0);
            int sc = pendingPadScroll.getAndSet(0);
            try {
                if (dx != 0 || dy != 0) client.sendPadUdp("move|" + dx + "|" + dy);
                if (sc != 0) client.sendPadUdp("scroll|" + sc);
            } catch (Exception ignored) {
            } finally {
                padFlushScheduled.set(false);
            }
            if (pendingPadDx.get() != 0 || pendingPadDy.get() != 0 || pendingPadScroll.get() != 0) {
                uiHandler.postDelayed(() -> schedulePadFlush(), 6L);
            }
        });
    }

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        Type.init(this);
        store = new SecurePairingStore(this);
        client = new PinnedDeckClient(this, store);
        pollExecutor = Executors.newSingleThreadExecutor();
        cmdExecutor = Executors.newFixedThreadPool(3);
        padUdpExecutor = Executors.newSingleThreadExecutor();
        uiHandler = new Handler(Looper.getMainLooper());

        buildUi();
        applyLookTheme();
        switchTab(0);

        if (Build.VERSION.SDK_INT >= 33
                && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, REQ_NOTIF);
        }

        // Background GitHub Releases OTA updater (zero Play Store needed)
        ApkAutoUpdater.checkAndDownloadAsync(this, new ApkAutoUpdater.Callback() {
            @Override public void onDownloading(String versionTag, int percent) {
                runOnUiThread(() -> {
                    if (tvUpdateBanner == null) return;
                    tvUpdateBanner.setText("Downloading update " + versionTag + " (" + percent + "%)...");
                    tvUpdateBanner.setVisibility(View.VISIBLE);
                });
            }
            @Override public void onUpdateReady(String versionTag, File apkFile) {
                stagedUpdateApk = apkFile;
                runOnUiThread(() -> {
                    if (tvUpdateBanner != null) {
                        tvUpdateBanner.setText("Update " + versionTag + " ready \u00B7 Tap to install");
                        tvUpdateBanner.setVisibility(View.VISIBLE);
                    }
                    // Automatic self-update whenever 'Install unknown apps' is already enabled
                    try {
                        if (getPackageManager().canRequestPackageInstalls()) {
                            ApkAutoUpdater.installApk(MainActivity.this, apkFile);
                        }
                    } catch (Exception ignored) { }
                });
            }
            @Override public void onError(String message) {
                // Silent on offline / rate-limit
            }
        });
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        ApkAutoUpdater.handleInstallIntent(this, intent);
    }

    @Override
    protected void onResume() {
        super.onResume();
        Motion.refreshReducedMotion();
        // Reload pairing secrets saved by QrPairingActivity so connection starts immediately.
        store.reload();
        refreshPairingSummary();
        refreshOtpRelayUi();
        uiHandler.removeCallbacks(pollRunnable);
        uiHandler.post(pollRunnable);
    }

    @Override
    protected void onPause() {
        uiHandler.removeCallbacks(pollRunnable);
        super.onPause();
    }

    private float dp(float v) {
        return v * getResources().getDisplayMetrics().density;
    }

    private GradientDrawable pillDrawable(int fill, int stroke, float radDp) {
        GradientDrawable gd = new GradientDrawable();
        gd.setColor(fill);
        gd.setCornerRadius(dp(radDp));
        gd.setStroke(Math.round(dp(1f)), stroke);
        return gd;
    }

    /**
     * Press feedback that lands on touch-down and releases on cancel, instead of
     * playing after the click has already happened.
     */
    private void attachPressFeedback(View v) {
        v.setOnTouchListener((view, ev) -> {
            switch (ev.getActionMasked()) {
                case android.view.MotionEvent.ACTION_DOWN:
                    if (!Motion.reduced()) {
                        view.animate().cancel();
                        view.animate().scaleX(0.97f).scaleY(0.97f).setDuration(80).start();
                    }
                    break;
                case android.view.MotionEvent.ACTION_UP:
                case android.view.MotionEvent.ACTION_CANCEL:
                    if (!Motion.reduced()) {
                        view.animate().cancel();
                        view.animate().scaleX(1f).scaleY(1f).setDuration(180).start();
                    }
                    break;
                default:
                    break;
            }
            return false;
        });
    }

    private IconButtonView makeIconButton(String icon, String label, int mode, int role) {
        IconButtonView b = new IconButtonView(this);
        b.setContent(icon, label);
        b.setMode(mode);
        boolean vertical = mode == IconButtonView.ICON_LABEL_VERTICAL;
        b.setRadiusDp(mode == IconButtonView.ICON_ONLY ? 60f : (vertical ? 18f : 14f));
        b.setPaddingDp(vertical ? 8f : 12f);
        b.setIconSizeDp(vertical ? 21f : 18f);
        b.setGapDp(vertical ? 8f : 8f);
        b.setMinHeightDp(vertical ? 72f : 42f);
        if (vertical) b.setLabelSizeSp(11f);
        registerChrome(b, role);
        return b;
    }

    private void registerChrome(IconButtonView b, int role) {
        b.setTag(role);
        chromeButtons.add(b);
        applyChromeTokens(b);
    }

    private void applyChromeTokens(IconButtonView b) {
        Object tag = b.getTag();
        int role = tag instanceof Integer ? (Integer) tag : ROLE_NEUTRAL;
        if (role == ROLE_SELF) return;

        int fill;
        int rim;
        int ink;
        switch (role) {
            case ROLE_INVERSE:
                fill = lightSurface ? Color.rgb(18, 20, 26) : Color.rgb(247, 247, 244);
                rim = lightSurface ? Color.argb(40, 0, 0, 0) : Color.argb(36, 255, 255, 255);
                ink = lightSurface ? Color.WHITE : Color.rgb(12, 12, 14);
                break;
            case ROLE_PRIMARY:
                fill = activeAccentColor;
                rim = Color.argb(72, 255, 255, 255);
                ink = Color.rgb(9, 11, 14);
                break;
            case ROLE_DANGER:
                fill = lightSurface ? Color.argb(28, 198, 46, 46) : Color.argb(54, 216, 66, 66);
                rim = lightSurface ? Color.argb(46, 198, 46, 46) : Color.argb(66, 255, 128, 128);
                ink = lightSurface ? Color.rgb(158, 26, 26) : Color.rgb(248, 113, 113);
                break;
            default:
                fill = lightSurface ? Color.argb(215, 255, 255, 255) : Color.argb(38, 255, 255, 255);
                rim = lightSurface ? Color.argb(40, 12, 16, 22) : Color.argb(46, 255, 255, 255);
                ink = lightSurface ? Color.rgb(16, 18, 22) : Color.WHITE;
                break;
        }
        b.setTokens(fill, rim, ink);
    }

    private void applyChrome() {
        for (IconButtonView b : chromeButtons) applyChromeTokens(b);
    }

    private int surfaceInk() {
        return lightSurface ? Color.rgb(16, 18, 22) : Color.rgb(246, 248, 251);
    }

    private int mutedInk() {
        return lightSurface ? Color.argb(180, 56, 62, 74) : Color.argb(178, 205, 214, 226);
    }

    private int neutralFill() {
        return lightSurface ? Color.argb(14, 12, 16, 22) : Color.argb(24, 255, 255, 255);
    }

    private void buildUi() {
        outerFrame = new FrameLayout(this);

        // Dedicated GPU-accelerated ambient backdrop layer
        ambientBackdrop = new View(this);
        outerFrame.addView(ambientBackdrop, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT));

        // Full-bleed blurred album-art backdrop for NotchPixel Deck's signature "Frosted" look
        ambientArtBg = new ImageView(this);
        ambientArtBg.setScaleType(ImageView.ScaleType.CENTER_CROP);
        ambientArtBg.setAlpha(0.55f);
        ambientArtBg.setVisibility(View.GONE);
        outerFrame.addView(ambientArtBg, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT));

        // Smooth flowing music-colored audio wave backdrop (Tab 1 Now ONLY)
        audioWaveBg = new AudioWaveBackgroundView(this);
        outerFrame.addView(audioWaveBg, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT));

        rootLayout = new LinearLayout(this);
        rootLayout.setOrientation(LinearLayout.VERTICAL);
        rootLayout.setPadding(Math.round(dp(14)), Math.round(dp(18)), Math.round(dp(14)), Math.round(dp(14)));
        outerFrame.addView(rootLayout, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT));

        // Sleek NotchPixel Deck top dynamic-island status pill (● Desk PC / ● Recording 0:13)
        topPillWrap = new LinearLayout(this);
        topPillWrap.setOrientation(LinearLayout.HORIZONTAL);
        topPillWrap.setGravity(Gravity.CENTER);

        topPill = new LinearLayout(this);
        topPill.setOrientation(LinearLayout.HORIZONTAL);
        topPill.setGravity(Gravity.CENTER_VERTICAL);
        topPill.setPadding(Math.round(dp(14)), Math.round(dp(7)), Math.round(dp(15)), Math.round(dp(7)));
        topPill.setOnClickListener(v -> {
            if (store.isPaired()) {
                switchTab(4);
                Toast.makeText(this, "Already paired with " + store.getPcName() + ". Use Forget PC to pair a different PC.", Toast.LENGTH_SHORT).show();
            } else {
                startActivityForResult(new Intent(this, QrPairingActivity.class), REQ_PAIR);
            }
        });

        topStatusDot = new View(this);
        LinearLayout.LayoutParams dotLp = new LinearLayout.LayoutParams(Math.round(dp(7)), Math.round(dp(7)));
        dotLp.rightMargin = Math.round(dp(8));
        topPill.addView(topStatusDot, dotLp);

        tvTopStatus = new TextView(this);
        tvTopStatus.setText(store.isPaired() ? store.getPcName() : "Pair PC");
        Type.style(tvTopStatus, 12.5f, Type.MEDIUM, -0.01f);
        tvTopStatus.setSingleLine(true);
        tvTopStatus.setEllipsize(android.text.TextUtils.TruncateAt.END);
        tvTopStatus.setMaxWidth(Math.round(dp(180)));
        topPill.addView(tvTopStatus);

        tvTopBadge = new TextView(this);
        tvTopBadge.setVisibility(View.GONE);
        topPill.addView(tvTopBadge);

        btnQuickPair = new Button(this);
        btnQuickPair.setVisibility(View.GONE);
        topPill.addView(btnQuickPair);

        topPillWrap.addView(topPill, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT));

        LinearLayout.LayoutParams topLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        topLp.topMargin = Math.round(dp(6));
        topLp.bottomMargin = Math.round(dp(10));
        rootLayout.addView(topPillWrap, topLp);

        tvBannerNotice = new TextView(this);
        Type.caption(tvBannerNotice);
        tvBannerNotice.setGravity(Gravity.CENTER);
        tvBannerNotice.setPadding(Math.round(dp(8)), 0, Math.round(dp(8)), Math.round(dp(8)));
        tvBannerNotice.setVisibility(View.GONE);
        rootLayout.addView(tvBannerNotice);

        tvUpdateBanner = new TextView(this);
        Type.style(tvUpdateBanner, 12f, Type.MEDIUM, 0f);
        tvUpdateBanner.setGravity(Gravity.CENTER);
        tvUpdateBanner.setTextColor(Color.rgb(77, 232, 244));
        tvUpdateBanner.setBackground(pillDrawable(Color.argb(46, 43, 228, 234), Color.argb(95, 77, 232, 244), 16));
        tvUpdateBanner.setPadding(Math.round(dp(14)), Math.round(dp(9)), Math.round(dp(14)), Math.round(dp(9)));
        tvUpdateBanner.setVisibility(View.GONE);
        tvUpdateBanner.setOnClickListener(v -> {
            if (stagedUpdateApk != null && stagedUpdateApk.exists()) {
                ApkAutoUpdater.installApk(this, stagedUpdateApk);
            }
        });
        LinearLayout.LayoutParams updLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        updLp.bottomMargin = Math.round(dp(10));
        rootLayout.addView(tvUpdateBanner, updLp);

        ScrollView scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.setVerticalScrollBarEnabled(false);
        scroll.setClipToPadding(false);
        scroll.setPadding(0, 0, 0, Math.round(dp(16)));
        contentHost = new FrameLayout(this);
        scroll.addView(contentHost);
        rootLayout.addView(scroll, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, 0, 1f));

        buildTabNow();
        buildTabPad();
        buildTabApps();
        buildTabModes();
        buildTabPc();

        contentHost.addView(tabNow);
        contentHost.addView(tabPad);
        contentHost.addView(tabApps);
        contentHost.addView(tabModes);
        contentHost.addView(tabPc);

        // Interactive Kyant0-style Liquid Glass sliding bottom taskbar
        bottomTabBar = new LiquidBottomBarView(this);
        bottomTabBar.setOnTabSelectedListener(this::switchTab);
        LinearLayout.LayoutParams botLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        botLp.topMargin = Math.round(dp(10));
        rootLayout.addView(bottomTabBar, botLp);

        setContentView(outerFrame);
    }

    private LinearLayout makeCardContainer() {
        LiquidGlassHelper.GlassContainer ll = new LiquidGlassHelper.GlassContainer(this, 22);
        ll.setOrientation(LinearLayout.VERTICAL);
        ll.setPadding(Math.round(dp(16)), Math.round(dp(16)), Math.round(dp(16)), Math.round(dp(16)));
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        lp.bottomMargin = Math.round(dp(12));
        ll.setLayoutParams(lp);
        ll.setGlassStyle(glassSurface, lightSurface, activeAccentColor);
        glassCards.add(ll);
        return ll;
    }

    private LinearLayout makeLiquidToggleRow(String label, LiquidToggleView toggle) {
        LinearLayout row = new LinearLayout(this);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setPadding(0, Math.round(dp(6)), 0, Math.round(dp(2)));
        TextView tv = new TextView(this);
        tv.setText(label);
        tv.setTextSize(13f);
        tv.setTextColor(Color.argb(225, 238, 240, 246));
        row.addView(tv, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));
        row.addView(toggle);
        return row;
    }

    private Button makeActionBtn(String text, int bg, int fg) {
        Button b = new Button(this);
        b.setText(text);
        b.setAllCaps(false);
        b.setTextColor(fg);
        Type.style(b, 12.5f, Type.MEDIUM, 0.008f);
        b.setMinHeight(0);
        b.setMinimumHeight(0);
        b.setStateListAnimator(null);
        b.setBackground(pillDrawable(bg, Color.argb(20, 255, 255, 255), 12));
        b.setPadding(Math.round(dp(12)), Math.round(dp(11)), Math.round(dp(12)), Math.round(dp(11)));
        return b;
    }

    private void buildTabNow() {
        tabNow = new LinearLayout(this);
        tabNow.setOrientation(LinearLayout.VERTICAL);
        tabNow.setGravity(Gravity.CENTER_HORIZONTAL);

        // Large centered rounded-square album art card (208dp, shows real PC album art + music icon fallback)
        final float artRad = dp(24);
        nowArtCard = new FrameLayout(this);
        nowArtCard.setBackground(pillDrawable(Color.argb(180, 18, 46, 36), Color.argb(46, 255, 255, 255), 24));
        nowArtCard.setClipToOutline(true);
        nowArtCard.setOutlineProvider(new ViewOutlineProvider() {
            @Override public void getOutline(View v, Outline o) { o.setRoundRect(0, 0, v.getWidth(), v.getHeight(), artRad); }
        });
        ivNowArt = new ImageView(this);
        ivNowArt.setScaleType(ImageView.ScaleType.CENTER_CROP);
        ivNowArt.setVisibility(View.GONE);
        nowArtCard.addView(ivNowArt, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT));

        ivNowIcon = new IconView(this, Icons.MUSIC, 46f, Color.argb(185, 238, 240, 244));
        nowArtCard.addView(ivNowIcon, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT));
        LinearLayout.LayoutParams artLp = new LinearLayout.LayoutParams(Math.round(dp(242)), Math.round(dp(242)));
        artLp.topMargin = Math.round(dp(10));
        artLp.bottomMargin = Math.round(dp(22));
        nowArtCard.setElevation(dp(14));
        tabNow.addView(nowArtCard, artLp);

        tvMediaApp = new TextView(this);
        tvMediaApp.setVisibility(View.GONE);
        tabNow.addView(tvMediaApp);

        tvMediaTitle = new TextView(this);
        tvMediaTitle.setText("Nothing playing");
        Type.style(tvMediaTitle, 20.5f, Type.SEMIBOLD, -0.022f);
        tvMediaTitle.setGravity(Gravity.CENTER);
        tvMediaTitle.setSingleLine(true);
        tvMediaTitle.setEllipsize(android.text.TextUtils.TruncateAt.END);
        tvMediaTitle.setPadding(Math.round(dp(8)), 0, Math.round(dp(8)), Math.round(dp(4)));
        tabNow.addView(tvMediaTitle);

        tvMediaArtist = new TextView(this);
        tvMediaArtist.setText("Play music or video on your PC");
        Type.style(tvMediaArtist, 13.5f, Type.REGULAR, 0f);
        tvMediaArtist.setGravity(Gravity.CENTER);
        tvMediaArtist.setSingleLine(true);
        tvMediaArtist.setEllipsize(android.text.TextUtils.TruncateAt.END);
        tabNow.addView(tvMediaArtist);

        sbSeek = new LiquidSliderView(this);
        sbSeek.setMax(100);
        sbSeek.setOnChangeListener(new LiquidSliderView.OnChangeListener() {
            @Override public void onChanged(int p, boolean fromUser) {
                if (fromUser && lastState.durSec > 0) {
                    int sec = (int) (lastState.durSec * (p / 100.0));
                    tvMediaTime.setText(fmtSec(sec));
                    if (tvMediaDur != null) tvMediaDur.setText(fmtSec(lastState.durSec));
                    long now = System.currentTimeMillis();
                    if (now - lastSeekSendMs >= 120L) {
                        lastSeekSendMs = now;
                        sendAsync(() -> client.sendMediaAction("a=seek&v=" + sec));
                    }
                }
            }
            @Override public void onStartTracking() { isSeekingMedia = true; }
            @Override public void onStopTracking(int p) {
                if (lastState.durSec > 0) {
                    int sec = (int) (lastState.durSec * (p / 100.0));
                    sendAsync(() -> client.sendMediaAction("a=seek&v=" + sec));
                }
                isSeekingMedia = false;
            }
        });
        LinearLayout.LayoutParams sLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        sLp.topMargin = Math.round(dp(18));
        tabNow.addView(sbSeek, sLp);

        LinearLayout timeRow = new LinearLayout(this);
        timeRow.setOrientation(LinearLayout.HORIZONTAL);
        timeRow.setPadding(Math.round(dp(4)), Math.round(dp(2)), Math.round(dp(4)), 0);
        tvMediaTime = new TextView(this);
        tvMediaTime.setText("0:00");
        Type.numeric(tvMediaTime, 11.5f);
        tvMediaTime.setGravity(Gravity.START);
        timeRow.addView(tvMediaTime, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));

        tvMediaDur = new TextView(this);
        tvMediaDur.setText("0:00");
        Type.numeric(tvMediaDur, 11.5f);
        tvMediaDur.setGravity(Gravity.END);
        timeRow.addView(tvMediaDur, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));
        tabNow.addView(timeRow, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));

        // 3 circular transport buttons (frosted Prev, solid white 64dp Play/Pause, frosted Next)
        LinearLayout transport = new LinearLayout(this);
        transport.setOrientation(LinearLayout.HORIZONTAL);
        transport.setGravity(Gravity.CENTER);
        transport.setPadding(0, Math.round(dp(20)), 0, Math.round(dp(22)));

        IconButtonView btnPrev = makeIconButton(Icons.PREV, "", IconButtonView.ICON_ONLY, ROLE_NEUTRAL);
        btnPrev.setPaddingDp(0f);
        btnPrev.setMinHeightDp(0f);
        btnPrev.setIconSizeDp(17f);
        btnPrev.setOnActionListener(() -> sendAsync(() -> client.sendMediaAction("a=prev")));

        btnPlayPause = makeIconButton(Icons.PAUSE, "", IconButtonView.ICON_ONLY, ROLE_INVERSE);
        btnPlayPause.setPaddingDp(0f);
        btnPlayPause.setMinHeightDp(0f);
        btnPlayPause.setIconSizeDp(22f);
        btnPlayPause.setOnActionListener(() -> {
            // Optimistic on release so the control never feels delayed.
            lastState.isPlaying = !lastState.isPlaying;
            btnPlayPause.setIcon(lastState.isPlaying ? Icons.PAUSE : Icons.PLAY);
            sendAsync(() -> client.sendMediaAction("a=play"));
        });

        IconButtonView btnNext = makeIconButton(Icons.NEXT, "", IconButtonView.ICON_ONLY, ROLE_NEUTRAL);
        btnNext.setPaddingDp(0f);
        btnNext.setMinHeightDp(0f);
        btnNext.setIconSizeDp(17f);
        btnNext.setOnActionListener(() -> sendAsync(() -> client.sendMediaAction("a=next")));

        LinearLayout.LayoutParams cSide1 = new LinearLayout.LayoutParams(Math.round(dp(52)), Math.round(dp(52)));
        cSide1.rightMargin = Math.round(dp(22));
        LinearLayout.LayoutParams cMid = new LinearLayout.LayoutParams(Math.round(dp(68)), Math.round(dp(68)));
        cMid.rightMargin = Math.round(dp(22));
        LinearLayout.LayoutParams cSide2 = new LinearLayout.LayoutParams(Math.round(dp(52)), Math.round(dp(52)));
        transport.addView(btnPrev, cSide1);
        transport.addView(btnPlayPause, cMid);
        transport.addView(btnNext, cSide2);
        tabNow.addView(transport);

        // Sleek bottom volume row (speaker circle + slider + numeric value)
        LinearLayout volRow = new LinearLayout(this);
        volRow.setOrientation(LinearLayout.HORIZONTAL);
        volRow.setGravity(Gravity.CENTER_VERTICAL);
        volRow.setPadding(Math.round(dp(4)), 0, Math.round(dp(4)), Math.round(dp(8)));

        btnMuteVol = makeIconButton(Icons.VOLUME, "", IconButtonView.ICON_ONLY, ROLE_NEUTRAL);
        btnMuteVol.setPaddingDp(0f);
        btnMuteVol.setMinHeightDp(0f);
        btnMuteVol.setIconSizeDp(16f);
        btnMuteVol.setOnActionListener(() -> {
            lastState.muted = !lastState.muted;
            btnMuteVol.setIcon(lastState.muted ? Icons.VOLUME_OFF : Icons.VOLUME);
            tvVolLabel.setText(lastState.muted ? "0" : String.valueOf(lastState.volume));
            sendAsync(() -> client.sendMediaAction("a=mute"));
        });
        volRow.addView(btnMuteVol, new LinearLayout.LayoutParams(Math.round(dp(38)), Math.round(dp(38))));

        sbVolume = new LiquidSliderView(this);
        sbVolume.setMax(100);
        sbVolume.setOnChangeListener(new LiquidSliderView.OnChangeListener() {
            @Override public void onChanged(int p, boolean fromUser) {
                if (fromUser) {
                    tvVolLabel.setText(String.valueOf(p));
                    long now = System.currentTimeMillis();
                    if (now - lastVolSendMs >= 90L) {
                        lastVolSendMs = now;
                        sendAsync(() -> client.sendMediaAction("a=vol&v=" + p));
                    }
                }
            }
            @Override public void onStartTracking() { isDraggingVolume = true; }
            @Override public void onStopTracking(int p) {
                tvVolLabel.setText(String.valueOf(p));
                sendAsync(() -> client.sendMediaAction("a=vol&v=" + p));
                isDraggingVolume = false;
            }
        });
        LinearLayout.LayoutParams vLp = new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f);
        vLp.leftMargin = Math.round(dp(8));
        vLp.rightMargin = Math.round(dp(8));
        volRow.addView(sbVolume, vLp);

        tvVolLabel = new TextView(this);
        tvVolLabel.setText("--");
        Type.numeric(tvVolLabel, 12.5f);
        tvVolLabel.setGravity(Gravity.END);
        volRow.addView(tvVolLabel, new LinearLayout.LayoutParams(Math.round(dp(34)), LinearLayout.LayoutParams.WRAP_CONTENT));
        tabNow.addView(volRow, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));

        // Hidden mic-mute ref so applyStateToUi keeps working cleanly
        btnMuteMic = makeActionBtn("Mic: Active", Color.argb(30, 255, 255, 255), Color.WHITE);
        btnMuteMic.setOnClickListener(v -> sendAsync(() -> client.sendModeAction("mic")));
        btnMuteMic.setVisibility(View.GONE);
        tabNow.addView(btnMuteMic);

        // Smooth Live Widgets Strip right on the Now screen (interpolated CPU/GPU/RAM + synced Clipboard/Files/To-Do)
        LinearLayout nowStatsRow = new LinearLayout(this);
        nowStatsRow.setOrientation(LinearLayout.HORIZONTAL);
        LinearLayout.LayoutParams nsLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        nsLp.topMargin = Math.round(dp(14));
        nsLp.bottomMargin = Math.round(dp(10));
        nowCardCpu = new LiquidStatCardView(this, "CPU", Color.rgb(43, 228, 234));
        nowCardGpu = new LiquidStatCardView(this, "GPU", Color.rgb(120, 175, 255));
        nowCardRam = new LiquidStatCardView(this, "RAM", Color.rgb(168, 130, 255));
        LinearLayout.LayoutParams nw1 = new LinearLayout.LayoutParams(0, Math.round(dp(86)), 1f);
        nw1.rightMargin = Math.round(dp(7));
        LinearLayout.LayoutParams nw2 = new LinearLayout.LayoutParams(0, Math.round(dp(86)), 1f);
        nw2.rightMargin = Math.round(dp(7));
        nowStatsRow.addView(nowCardCpu, nw1);
        nowStatsRow.addView(nowCardGpu, nw2);
        nowStatsRow.addView(nowCardRam, new LinearLayout.LayoutParams(0, Math.round(dp(86)), 1f));
        tabNow.addView(nowStatsRow, nsLp);

        LinearLayout widgetDeckCard = makeCardContainer();
        LinearLayout wTabs = new LinearLayout(this);
        wTabs.setOrientation(LinearLayout.HORIZONTAL);
        String[] wLabels = {"Clipboard", "Files", "To-Do"};
        String[] wIcons = {Icons.CLIPBOARD, Icons.FILE, Icons.CHECK_SQUARE};
        for (int i = 0; i < 3; i++) {
            final int wi = i;
            IconButtonView wb = makeIconButton(wIcons[i], wLabels[i],
                    IconButtonView.ICON_LABEL_HORIZONTAL, ROLE_SELF);
            wb.setIconSizeDp(14f);
            wb.setGapDp(6f);
            wb.setLabelSizeSp(11f);
            wb.setPaddingDp(7f);
            wb.setMinHeightDp(38f);
            wb.setOnActionListener(() -> {
                activeNowWidget = wi;
                try { android.transition.TransitionManager.beginDelayedTransition(widgetDeckCard); } catch (Exception ignored) {}
                rebuildNowWidgets(lastState);
            });
            nowWidgetBtns[i] = wb;
            LinearLayout.LayoutParams wLp = new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f);
            if (i < 2) wLp.rightMargin = Math.round(dp(6));
            wTabs.addView(wb, wLp);
        }
        widgetDeckCard.addView(wTabs);

        nowWidgetContent = new LinearLayout(this);
        nowWidgetContent.setOrientation(LinearLayout.VERTICAL);
        nowWidgetContent.setPadding(0, Math.round(dp(10)), 0, 0);
        widgetDeckCard.addView(nowWidgetContent);
        tabNow.addView(widgetDeckCard);
        rebuildNowWidgets(lastState);
    }

    private void rebuildNowWidgets(PinnedDeckClient.PcState st) {
        if (nowWidgetContent == null || st == null) return;
        for (int i = 0; i < 3; i++) {
            if (nowWidgetBtns[i] == null) continue;
            boolean sel = i == activeNowWidget;
            nowWidgetBtns[i].setTokens(
                    sel ? activeAccentColor
                        : (lightSurface ? Color.argb(14, 12, 16, 22) : Color.argb(22, 255, 255, 255)),
                    Color.TRANSPARENT,
                    sel ? Color.rgb(10, 12, 16)
                        : (lightSurface ? Color.rgb(52, 58, 70) : Color.argb(212, 235, 238, 245)));
        }
        nowWidgetContent.removeAllViews();
        if (activeNowWidget == 0) {
            if (st.clipboard.isEmpty()) {
                nowWidgetContent.addView(makeWidgetEmptyRow("No PC clipboard items yet"));
            } else {
                int n = Math.min(4, st.clipboard.size());
                for (int i = 0; i < n; i++) {
                    final PinnedDeckClient.ClipItem ci = st.clipboard.get(i);
                    View row = makeWidgetRow(ci.text.replace('\n', ' '),
                            ci.pinned ? Icons.BOOKMARK : Icons.CLIPBOARD, false);
                    attachPressFeedback(row);
                    row.setOnClickListener(v -> {
                        try {
                            ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
                            if (cm != null) cm.setPrimaryClip(ClipData.newPlainText("OpenPixel", ci.text));
                            Toast.makeText(this, "Copied to phone clipboard", Toast.LENGTH_SHORT).show();
                        } catch (Exception ignored) {}
                    });
                    nowWidgetContent.addView(row);
                }
            }
        } else if (activeNowWidget == 1) {
            if (st.shelf.isEmpty()) {
                nowWidgetContent.addView(makeWidgetEmptyRow("Drop files onto your PC Notch Shelf"));
            } else {
                int n = Math.min(4, st.shelf.size());
                for (int i = 0; i < n; i++) {
                    nowWidgetContent.addView(makeShelfItemView(st.shelf.get(i)));
                }
            }
        } else {
            if (st.todos.isEmpty()) {
                nowWidgetContent.addView(makeWidgetEmptyRow("No PC To-Do tasks yet (add in PC tab)"));
            } else {
                int n = Math.min(5, st.todos.size());
                for (int i = 0; i < n; i++) {
                    final PinnedDeckClient.TodoItem ti = st.todos.get(i);
                    View row = makeWidgetRow(ti.text,
                            ti.done ? Icons.CHECK_SQUARE : Icons.SQUARE, ti.done);
                    attachPressFeedback(row);
                    row.setOnClickListener(v -> sendAsync(() -> client.toggleTodo(ti.index)));
                    nowWidgetContent.addView(row);
                }
            }
        }
    }

    private View makeShelfItemView(final PinnedDeckClient.ShelfItem sf) {
        LinearLayout row = new LinearLayout(this);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setBackground(pillDrawable(Color.argb(32, 255, 255, 255), Color.argb(28, 255, 255, 255), 14));
        row.setPadding(Math.round(dp(8)), Math.round(dp(8)), Math.round(dp(12)), Math.round(dp(8)));

        int thumbSz = Math.round(dp(44));
        Bitmap thumbBmp = (sf.isImage && sf.thumbB64 != null && !sf.thumbB64.isEmpty())
                ? decodeBase64Bitmap(sf.thumbB64)
                : null;
        if (thumbBmp != null) {
            ImageView iv = new ImageView(this);
            iv.setImageBitmap(thumbBmp);
            iv.setScaleType(ImageView.ScaleType.CENTER_CROP);
            final float rPx = dp(10);
            iv.setClipToOutline(true);
            iv.setOutlineProvider(new ViewOutlineProvider() {
                @Override public void getOutline(View v, Outline o) { o.setRoundRect(0, 0, v.getWidth(), v.getHeight(), rPx); }
            });
            LinearLayout.LayoutParams iLp = new LinearLayout.LayoutParams(thumbSz, thumbSz);
            iLp.rightMargin = Math.round(dp(10));
            row.addView(iv, iLp);
        } else {
            TextView badge = new TextView(this);
            badge.setText(sf.ext == null || sf.ext.isEmpty() ? "FILE" : (sf.ext.length() > 4 ? sf.ext.substring(0, 4) : sf.ext));
            Type.label(badge);
            badge.setGravity(Gravity.CENTER);
            badge.setTextColor(Color.WHITE);
            badge.setBackground(pillDrawable(Color.argb(65, Color.red(activeAccentColor), Color.green(activeAccentColor), Color.blue(activeAccentColor)),
                    Color.argb(40, 255, 255, 255), 10));
            LinearLayout.LayoutParams bLp = new LinearLayout.LayoutParams(thumbSz, thumbSz);
            bLp.rightMargin = Math.round(dp(10));
            row.addView(badge, bLp);
        }

        LinearLayout meta = new LinearLayout(this);
        meta.setOrientation(LinearLayout.VERTICAL);
        TextView tvName = new TextView(this);
        tvName.setText(sf.name);
        Type.style(tvName, 12.5f, Type.MEDIUM, 0f);
        tvName.setSingleLine(true);
        tvName.setEllipsize(android.text.TextUtils.TruncateAt.MIDDLE);
        tvName.setTextColor(surfaceInk());
        meta.addView(tvName);

        long kb = Math.max(1L, sf.sizeBytes / 1024L);
        TextView tvSub = new TextView(this);
        tvSub.setText((sf.isImage ? "Image · " : "") + kb + " KB · Tap to download or copy");
        Type.caption(tvSub);
        tvSub.setSingleLine(true);
        tvSub.setTextColor(mutedInk());
        meta.addView(tvSub);

        row.addView(meta, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));

        attachPressFeedback(row);
        row.setOnClickListener(v -> showShelfItemActions(sf, thumbBmp));

        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        lp.bottomMargin = Math.round(dp(7));
        row.setLayoutParams(lp);
        return row;
    }

    private void showShelfItemActions(final PinnedDeckClient.ShelfItem sf, final Bitmap previewBmp) {
        LinearLayout box = new LinearLayout(this);
        box.setOrientation(LinearLayout.VERTICAL);
        box.setGravity(Gravity.CENTER_HORIZONTAL);
        box.setPadding(Math.round(dp(20)), Math.round(dp(14)), Math.round(dp(20)), Math.round(dp(6)));
        if (previewBmp != null) {
            ImageView iv = new ImageView(this);
            iv.setImageBitmap(previewBmp);
            iv.setScaleType(ImageView.ScaleType.FIT_CENTER);
            LinearLayout.LayoutParams iLp = new LinearLayout.LayoutParams(Math.round(dp(180)), Math.round(dp(140)));
            iLp.bottomMargin = Math.round(dp(10));
            box.addView(iv, iLp);
        }
        TextView info = new TextView(this);
        long kb = Math.max(1L, sf.sizeBytes / 1024L);
        info.setText(sf.name + " (" + kb + " KB)");
        info.setTextSize(12.5f);
        box.addView(info);

        new AlertDialog.Builder(this)
                .setTitle("PC Shelf File")
                .setView(box)
                .setPositiveButton("Download", (d, w) -> {
                    Toast.makeText(this, "Downloading " + sf.name + "...", Toast.LENGTH_SHORT).show();
                    cmdExecutor.execute(() -> {
                        try {
                            byte[] bytes = client.downloadShelfFile(sf.index);
                            boolean saved = saveBytesToDownloads(sf.name, bytes, sf.isImage);
                            runOnUiThread(() -> Toast.makeText(this,
                                    saved ? ("Saved to Downloads: " + sf.name) : "Could not save file",
                                    Toast.LENGTH_SHORT).show());
                        } catch (Exception ex) {
                            runOnUiThread(() -> Toast.makeText(this, "Download failed: " + ex.getMessage(), Toast.LENGTH_SHORT).show());
                        }
                    });
                })
                .setNeutralButton("Copy", (d, w) -> {
                    try {
                        ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
                        if (cm != null) cm.setPrimaryClip(ClipData.newPlainText("OpenPixel Shelf", sf.name));
                        Toast.makeText(this, "Copied to clipboard", Toast.LENGTH_SHORT).show();
                    } catch (Exception ignored) {}
                })
                .setNegativeButton("Cancel", null)
                .show();
    }

    private boolean saveBytesToDownloads(String fileName, byte[] data, boolean isImage) {
        try {
            if (android.os.Build.VERSION.SDK_INT >= 29) {
                android.content.ContentValues cv = new android.content.ContentValues();
                cv.put(android.provider.MediaStore.Downloads.DISPLAY_NAME, fileName);
                cv.put(android.provider.MediaStore.Downloads.MIME_TYPE, isImage ? "image/*" : "application/octet-stream");
                cv.put(android.provider.MediaStore.Downloads.RELATIVE_PATH, android.os.Environment.DIRECTORY_DOWNLOADS + "/OpenPixel");
                android.net.Uri uri = getContentResolver().insert(android.provider.MediaStore.Downloads.EXTERNAL_CONTENT_URI, cv);
                if (uri == null) return false;
                try (java.io.OutputStream os = getContentResolver().openOutputStream(uri)) {
                    if (os == null) return false;
                    os.write(data);
                }
                return true;
            } else {
                java.io.File dir = new java.io.File(android.os.Environment.getExternalStoragePublicDirectory(
                        android.os.Environment.DIRECTORY_DOWNLOADS), "OpenPixel");
                dir.mkdirs();
                java.io.File out = new java.io.File(dir, fileName);
                try (java.io.FileOutputStream fos = new java.io.FileOutputStream(out)) {
                    fos.write(data);
                }
                return true;
            }
        } catch (Exception ignored) {
            return false;
        }
    }

    private TextView makeWidgetEmptyRow(String msg) {
        TextView tv = new TextView(this);
        tv.setText(msg);
        Type.caption(tv);
        tv.setTextColor(mutedInk());
        tv.setPadding(Math.round(dp(4)), Math.round(dp(4)), Math.round(dp(4)), Math.round(dp(4)));
        return tv;
    }

    private View makeWidgetRow(String text, String icon, boolean done) {
        LinearLayout row = new LinearLayout(this);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setBackground(pillDrawable(
                done ? (lightSurface ? Color.argb(24, 30, 150, 80) : Color.argb(26, 48, 209, 88))
                     : (lightSurface ? Color.argb(18, 12, 16, 22) : Color.argb(24, 255, 255, 255)),
                lightSurface ? Color.argb(24, 12, 16, 22) : Color.argb(20, 255, 255, 255), 12));
        row.setPadding(Math.round(dp(11)), Math.round(dp(9)), Math.round(dp(12)), Math.round(dp(9)));

        IconView mark = new IconView(this, icon, 15f,
                done ? Color.rgb(48, 209, 88) : mutedInk());
        row.addView(mark);

        TextView tv = new TextView(this);
        tv.setText(text);
        Type.body(tv);
        tv.setSingleLine(true);
        tv.setTextColor(done
                ? (lightSurface ? Color.argb(150, 40, 48, 60) : Color.argb(158, 200, 208, 220))
                : surfaceInk());
        LinearLayout.LayoutParams tLp = new LinearLayout.LayoutParams(
                0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f);
        tLp.leftMargin = Math.round(dp(9));
        row.addView(tv, tLp);

        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        lp.bottomMargin = Math.round(dp(6));
        row.setLayoutParams(lp);
        return row;
    }

    private void buildTabPad() {
        tabPad = new LinearLayout(this);
        tabPad.setOrientation(LinearLayout.VERTICAL);

        padCanvas = new PadCanvasView(this, new PadCanvasView.PadActionSink() {
            @Override public void onMove(int dx, int dy) {
                pendingPadDx.addAndGet(dx);
                pendingPadDy.addAndGet(dy);
                schedulePadFlush();
            }
            @Override public void onScroll(int dy) {
                pendingPadScroll.addAndGet(dy);
                schedulePadFlush();
            }
            @Override public void onLeftClick() { padUdpExecutor.execute(() -> client.sendPadUdp("lclick")); }
            @Override public void onRightClick() { padUdpExecutor.execute(() -> client.sendPadUdp("rclick")); }
            @Override public void onDragStart() { padUdpExecutor.execute(() -> client.sendPadUdp("drag_start")); }
            @Override public void onDragEnd() { padUdpExecutor.execute(() -> client.sendPadUdp("drag_end")); }
            @Override public void onRelease() {
                // Immediately drop any residual deltas when finger lifts -> zero drift!
                pendingPadDx.set(0);
                pendingPadDy.set(0);
                pendingPadScroll.set(0);
            }
        });
        LinearLayout.LayoutParams padLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        padLp.bottomMargin = Math.round(dp(10));
        tabPad.addView(padCanvas, padLp);

        // Signature NotchPixel Deck mouse action bar: [ Left ] [ Right ] [ Keyboard ]
        LinearLayout clickRow = new LinearLayout(this);
        clickRow.setOrientation(LinearLayout.HORIZONTAL);
        clickRow.setGravity(Gravity.CENTER_VERTICAL);
        LinearLayout.LayoutParams clickRowLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        clickRowLp.bottomMargin = Math.round(dp(10));

        Button btnLeftClick = makeActionBtn("Left", Color.argb(40, 255, 255, 255), Color.WHITE);
        btnLeftClick.setBackground(pillDrawable(Color.argb(40, 255, 255, 255), Color.argb(48, 255, 255, 255), 16));
        btnLeftClick.setMinHeight(Math.round(dp(50)));
        btnLeftClick.setOnClickListener(v -> padUdpExecutor.execute(() -> client.sendPadUdp("lclick")));
        LinearLayout.LayoutParams lcLp = new LinearLayout.LayoutParams(0, Math.round(dp(50)), 1f);
        lcLp.rightMargin = Math.round(dp(8));
        clickRow.addView(btnLeftClick, lcLp);

        Button btnRightClick = makeActionBtn("Right", Color.argb(40, 255, 255, 255), Color.WHITE);
        btnRightClick.setBackground(pillDrawable(Color.argb(40, 255, 255, 255), Color.argb(48, 255, 255, 255), 16));
        btnRightClick.setMinHeight(Math.round(dp(50)));
        btnRightClick.setOnClickListener(v -> padUdpExecutor.execute(() -> client.sendPadUdp("rclick")));
        LinearLayout.LayoutParams rcLp = new LinearLayout.LayoutParams(0, Math.round(dp(50)), 1f);
        rcLp.rightMargin = Math.round(dp(8));
        clickRow.addView(btnRightClick, rcLp);

        IconButtonView btnKbToggle = makeIconButton(Icons.KEYBOARD, "", IconButtonView.ICON_ONLY, ROLE_NEUTRAL);
        btnKbToggle.setRadiusDp(16f);
        btnKbToggle.setIconSizeDp(19f);
        btnKbToggle.setMinHeightDp(50f);
        btnKbToggle.setPaddingDp(0f);
        btnKbToggle.setOnActionListener(() -> {
            if (padKbRow != null) {
                boolean show = padKbRow.getVisibility() != View.VISIBLE;
                padKbRow.setVisibility(show ? View.VISIBLE : View.GONE);
                if (show && etPadType != null) {
                    etPadType.requestFocus();
                    android.view.inputmethod.InputMethodManager imm =
                            (android.view.inputmethod.InputMethodManager) getSystemService(INPUT_METHOD_SERVICE);
                    if (imm != null) imm.showSoftInput(etPadType, android.view.inputmethod.InputMethodManager.SHOW_IMPLICIT);
                }
            }
        });
        clickRow.addView(btnKbToggle, new LinearLayout.LayoutParams(Math.round(dp(54)), Math.round(dp(50))));
        tabPad.addView(clickRow, clickRowLp);

        // Sleek floating keyboard bar (matches screenshot 2: rounded translucent text box + x clear + white Send pill)
        padKbRow = new LinearLayout(this);
        padKbRow.setOrientation(LinearLayout.HORIZONTAL);
        padKbRow.setGravity(Gravity.CENTER_VERTICAL);
        padKbRow.setVisibility(View.GONE);
        LinearLayout.LayoutParams kbRowLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        kbRowLp.bottomMargin = Math.round(dp(10));

        LinearLayout inputPill = new LinearLayout(this);
        inputPill.setOrientation(LinearLayout.HORIZONTAL);
        inputPill.setGravity(Gravity.CENTER_VERTICAL);
        inputPill.setBackground(pillDrawable(Color.argb(46, 255, 255, 255), Color.argb(56, 255, 255, 255), 22));
        inputPill.setPadding(Math.round(dp(14)), Math.round(dp(4)), Math.round(dp(8)), Math.round(dp(4)));

        etPadType = new EditText(this);
        etPadType.setHint("Type to PC");
        etPadType.setSingleLine(true);
        etPadType.setBackground(null);
        Type.body(etPadType);
        etPadType.setTextColor(Color.WHITE);
        etPadType.setHintTextColor(Color.argb(165, 225, 232, 240));
        etPadType.setImeOptions(EditorInfo.IME_ACTION_SEND);
        etPadType.setOnEditorActionListener((v, actionId, event) -> {
            if (actionId == EditorInfo.IME_ACTION_SEND || actionId == EditorInfo.IME_ACTION_DONE) {
                sendPadTypedText();
                return true;
            }
            return false;
        });
        inputPill.addView(etPadType, new LinearLayout.LayoutParams(0, Math.round(dp(38)), 1f));

        TextView btnClear = new TextView(this);
        btnClear.setText("\u00D7");
        Type.style(btnClear, 18f, Type.REGULAR, 0f);
        btnClear.setTextColor(Color.argb(180, 235, 240, 248));
        btnClear.setPadding(Math.round(dp(8)), Math.round(dp(4)), Math.round(dp(8)), Math.round(dp(4)));
        btnClear.setOnClickListener(v -> etPadType.setText(""));
        inputPill.addView(btnClear);

        LinearLayout.LayoutParams ipLp = new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f);
        ipLp.rightMargin = Math.round(dp(8));
        padKbRow.addView(inputPill, ipLp);

        Button btnSendType = makeActionBtn("Send", Color.WHITE, Color.rgb(14, 16, 20));
        btnSendType.setBackground(pillDrawable(Color.WHITE, Color.TRANSPARENT, 22));
        btnSendType.setPadding(Math.round(dp(18)), Math.round(dp(10)), Math.round(dp(18)), Math.round(dp(10)));
        btnSendType.setOnClickListener(v -> sendPadTypedText());
        padKbRow.addView(btnSendType, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.WRAP_CONTENT, Math.round(dp(44))));
        tabPad.addView(padKbRow, kbRowLp);

        // Copy/Paste/Undo + Pointer & Scroll settings card below on scroll
        LinearLayout kbCard = makeCardContainer();

        LinearLayout clipRow = new LinearLayout(this);
        clipRow.setOrientation(LinearLayout.HORIZONTAL);
        clipRow.setPadding(0, Math.round(dp(8)), 0, Math.round(dp(10)));
        String[][] clips = {{"Copy", "copy", Icons.COPY}, {"Paste", "paste", Icons.PASTE}, {"Undo", "undo", Icons.UNDO}};
        for (int i = 0; i < clips.length; i++) {
            final String act = clips[i][1];
            IconButtonView b = makeIconButton(clips[i][2], clips[i][0],
                    IconButtonView.ICON_LABEL_HORIZONTAL, ROLE_NEUTRAL);
            b.setIconSizeDp(14f);
            b.setGapDp(6f);
            b.setLabelSizeSp(11.5f);
            b.setPaddingDp(6f);
            b.setMinHeightDp(40f);
            b.setOnActionListener(() -> sendAsync(() -> client.sendPadAction("a=" + act)));
            LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f);
            if (i < clips.length - 1) lp.rightMargin = Math.round(dp(6));
            clipRow.addView(b, lp);
        }
        kbCard.addView(clipRow);

        // Pointer & Scroll speeds + Trail/Haptics
        String[] speedNames = {"Slow", "Normal", "Fast", "Faster"};
        TextView tvPs = new TextView(this);
        tvPs.setText("Pointer speed");
        Type.caption(tvPs);
        tvPs.setTextColor(mutedInk());
        tvPs.setPadding(0, 0, 0, Math.round(dp(6)));
        kbCard.addView(tvPs);
        LinearLayout psRow = new LinearLayout(this);
        psRow.setOrientation(LinearLayout.HORIZONTAL);
        for (int i = 0; i < 4; i++) {
            final int idx = i;
            Button b = makeActionBtn(speedNames[i], Color.rgb(32, 37, 47), Color.WHITE);
            b.setTextSize(11.5f);
            b.setOnClickListener(v -> { store.setPadSpeed(idx); refreshPadPrefs(); });
            padSpeedBtns[i] = b;
            psRow.addView(b, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));
        }
        kbCard.addView(psRow);

        TextView tvSs = new TextView(this);
        tvSs.setText("Two-finger scroll speed");
        Type.caption(tvSs);
        tvSs.setTextColor(mutedInk());
        tvSs.setPadding(0, Math.round(dp(8)), 0, Math.round(dp(6)));
        kbCard.addView(tvSs);
        LinearLayout ssRow = new LinearLayout(this);
        ssRow.setOrientation(LinearLayout.HORIZONTAL);
        for (int i = 0; i < 4; i++) {
            final int idx = i;
            Button b = makeActionBtn(speedNames[i], Color.rgb(32, 37, 47), Color.WHITE);
            b.setTextSize(11.5f);
            b.setOnClickListener(v -> { store.setScrollSpeed(idx); refreshPadPrefs(); });
            scrollSpeedBtns[i] = b;
            ssRow.addView(b, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));
        }
        kbCard.addView(ssRow);

        swTrailToggle = new LiquidToggleView(this);
        swTrailToggle.setChecked(store.isTrailEnabled());
        swTrailToggle.setOnCheckedChangeListener(checked -> { store.setTrailEnabled(checked); refreshPadPrefs(); });
        kbCard.addView(makeLiquidToggleRow("Dot-matrix pointer trail", swTrailToggle));

        swHapticsToggle = new LiquidToggleView(this);
        swHapticsToggle.setChecked(store.isHapticsEnabled());
        swHapticsToggle.setOnCheckedChangeListener(checked -> { store.setHapticsEnabled(checked); refreshPadPrefs(); });
        kbCard.addView(makeLiquidToggleRow("Subtle touch haptics", swHapticsToggle));

        tabPad.addView(kbCard);
        refreshPadPrefs();
    }

    private void sendPadTypedText() {
        final String txt = etPadType.getText().toString();
        if (!txt.isEmpty()) {
            etPadType.setText("");
            sendAsync(() -> client.sendPadAction("a=type&text=" + URLEncoder.encode(txt, "UTF-8")));
        }
    }

    private void refreshPadPrefs() {
        padCanvas.configure(store.getPadSpeed(), store.getScrollSpeed(),
                store.isTrailEnabled(), store.isHapticsEnabled(), lightSurface);
        for (int i = 0; i < 4; i++) {
            boolean pSel = store.getPadSpeed() == i;
            padSpeedBtns[i].setBackground(pillDrawable(
                    pSel ? activeAccentColor : neutralFill(), Color.TRANSPARENT, 10));
            padSpeedBtns[i].setTextColor(pSel ? Color.rgb(8, 12, 16) : surfaceInk());

            boolean sSel = store.getScrollSpeed() == i;
            scrollSpeedBtns[i].setBackground(pillDrawable(
                    sSel ? activeAccentColor : neutralFill(), Color.TRANSPARENT, 10));
            scrollSpeedBtns[i].setTextColor(sSel ? Color.rgb(8, 12, 16) : surfaceInk());
        }
    }

    private void buildTabApps() {
        tabApps = new LinearLayout(this);
        tabApps.setOrientation(LinearLayout.VERTICAL);

        LinearLayout card = makeCardContainer();
        appsCardHeader = new LinearLayout(this);
        appsCardHeader.setOrientation(LinearLayout.HORIZONTAL);
        appsCardHeader.setGravity(Gravity.CENTER_VERTICAL);
        LinearLayout.LayoutParams hLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        hLp.bottomMargin = Math.round(dp(12));
        appsCardHeader.setLayoutParams(hLp);

        TextView hdr = new TextView(this);
        hdr.setText("Stream Deck");
        hdr.setTextSize(15f);
        hdr.setTextColor(Color.WHITE);
        hdr.getPaint().setFakeBoldText(true);
        appsCardHeader.addView(hdr, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));

        btnDeckFullscreen = makeIconButton(Icons.EXPAND, "Landscape",
                IconButtonView.ICON_LABEL_HORIZONTAL, ROLE_NEUTRAL);
        btnDeckFullscreen.setIconSizeDp(14f);
        btnDeckFullscreen.setLabelSizeSp(11f);
        btnDeckFullscreen.setGapDp(6f);
        btnDeckFullscreen.setPaddingDp(10f);
        btnDeckFullscreen.setMinHeightDp(36f);
        btnDeckFullscreen.setOnActionListener(this::toggleDeckFullscreen);
        appsCardHeader.addView(btnDeckFullscreen);
        card.addView(appsCardHeader);

        // Split container: Left = compact Stream Deck grid, Right = Landscape control sidebar (visible in Fullscreen)
        deckSplitRow = new LinearLayout(this);
        deckSplitRow.setOrientation(LinearLayout.HORIZONTAL);
        deckSplitRow.setGravity(Gravity.CENTER_VERTICAL);

        appsGrid = new GridLayout(this);
        appsGrid.setColumnCount(3);
        appsGrid.setUseDefaultMargins(false);
        deckSplitRow.addView(appsGrid, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));

        deckSidebar = new LinearLayout(this);
        deckSidebar.setOrientation(LinearLayout.VERTICAL);
        deckSidebar.setVisibility(View.GONE);
        deckSidebar.setPadding(Math.round(dp(10)), 0, 0, 0);

                btnSideAudioMute = makeIconButton(Icons.VOLUME, "Mute audio",
                IconButtonView.ICON_LABEL_HORIZONTAL, ROLE_NEUTRAL);
        btnSideAudioMute.setIconSizeDp(15f);
        btnSideAudioMute.setGapDp(7f);
        btnSideAudioMute.setLabelSizeSp(11f);
        btnSideAudioMute.setPaddingDp(10f);
        btnSideAudioMute.setOnActionListener(() -> sendAsync(() -> client.sendMediaAction("a=mute")));

        btnSideMicMute = makeIconButton(Icons.MIC_OFF, "Mute mic",
                IconButtonView.ICON_LABEL_HORIZONTAL, ROLE_NEUTRAL);
        btnSideMicMute.setIconSizeDp(15f);
        btnSideMicMute.setGapDp(7f);
        btnSideMicMute.setLabelSizeSp(11f);
        btnSideMicMute.setPaddingDp(10f);
        btnSideMicMute.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("mic")));

        btnSideTestAudio = makeIconButton(Icons.MUSIC, "Test audio",
                IconButtonView.ICON_LABEL_HORIZONTAL, ROLE_NEUTRAL);
        btnSideTestAudio.setIconSizeDp(15f);
        btnSideTestAudio.setGapDp(7f);
        btnSideTestAudio.setLabelSizeSp(11f);
        btnSideTestAudio.setPaddingDp(10f);
        btnSideTestAudio.setOnActionListener(() -> sendAsync(() -> client.testAudio()));

        IconButtonView btnSideExit = makeIconButton(Icons.CLOSE, "Exit deck",
                IconButtonView.ICON_LABEL_HORIZONTAL, ROLE_NEUTRAL);
        btnSideExit.setIconSizeDp(15f);
        btnSideExit.setGapDp(7f);
        btnSideExit.setLabelSizeSp(11f);
        btnSideExit.setPaddingDp(10f);
        btnSideExit.setOnActionListener(this::toggleDeckFullscreen);

        LinearLayout.LayoutParams sbLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, Math.round(dp(44)));
        sbLp.bottomMargin = Math.round(dp(7));
        deckSidebar.addView(btnSideAudioMute, new LinearLayout.LayoutParams(sbLp));
        deckSidebar.addView(btnSideMicMute, new LinearLayout.LayoutParams(sbLp));
        deckSidebar.addView(btnSideTestAudio, new LinearLayout.LayoutParams(sbLp));
        deckSidebar.addView(btnSideExit, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, Math.round(dp(44))));

        deckSplitRow.addView(deckSidebar, new LinearLayout.LayoutParams(
                Math.round(dp(138)), LinearLayout.LayoutParams.WRAP_CONTENT));
        card.addView(deckSplitRow);

        btnAddSlotRef = makeIconButton(Icons.PLUS, "Pin app to deck",
                IconButtonView.ICON_LABEL_HORIZONTAL, ROLE_PRIMARY);
        btnAddSlotRef.setIconSizeDp(15f);
        btnAddSlotRef.setLabelSizeSp(12f);
        btnAddSlotRef.setMinHeightDp(44f);
        btnAddSlotRef.setOnActionListener(this::showAddAppDialog);
        LinearLayout.LayoutParams aLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        aLp.topMargin = Math.round(dp(14));
        card.addView(btnAddSlotRef, aLp);

        tabApps.addView(card);
        rebuildAppsGrid();
    }

    private void toggleDeckFullscreen() {
        deckFullscreen = !deckFullscreen;
        topPillWrap.setVisibility(deckFullscreen ? View.GONE : View.VISIBLE);
        bottomTabBar.setVisibility(deckFullscreen ? View.GONE : View.VISIBLE);
        if (appsCardHeader != null) appsCardHeader.setVisibility(deckFullscreen ? View.GONE : View.VISIBLE);
        if (btnAddSlotRef != null) btnAddSlotRef.setVisibility(deckFullscreen ? View.GONE : View.VISIBLE);
        if (deckSidebar != null) deckSidebar.setVisibility(deckFullscreen ? View.VISIBLE : View.GONE);
        rootLayout.setPadding(
                Math.round(dp(deckFullscreen ? 8 : 14)),
                Math.round(dp(deckFullscreen ? 6 : 18)),
                Math.round(dp(deckFullscreen ? 8 : 14)),
                Math.round(dp(deckFullscreen ? 6 : 14)));
        try {
            setRequestedOrientation(deckFullscreen
                    ? android.content.pm.ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
                    : android.content.pm.ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED);
            View decor = getWindow().getDecorView();
            if (deckFullscreen) {
                decor.setSystemUiVisibility(
                        View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
                                | View.SYSTEM_UI_FLAG_FULLSCREEN
                                | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION);
            } else {
                decor.setSystemUiVisibility(View.SYSTEM_UI_FLAG_VISIBLE);
            }
        } catch (Exception ignored) {}
        rebuildAppsGrid();
    }

    private static Bitmap decodeBase64Bitmap(String b64) {
        if (b64 == null || b64.isEmpty()) return null;
        try {
            byte[] raw = Base64.decode(b64, Base64.DEFAULT);
            return BitmapFactory.decodeByteArray(raw, 0, raw.length);
        } catch (Exception ignored) { return null; }
    }

    private View makeStreamDeckKey(String iconGlyph, String iconB64, String label, int badgeColor, boolean configured, Runnable onTap) {
        LinearLayout key = new LinearLayout(this);
        key.setOrientation(LinearLayout.VERTICAL);
        key.setGravity(Gravity.CENTER);
        key.setPadding(Math.round(dp(6)), Math.round(dp(10)), Math.round(dp(6)), Math.round(dp(10)));
        int fill = configured
                ? (lightSurface ? Color.argb(225, 255, 255, 255) : Color.argb(50, 255, 255, 255))
                : (lightSurface ? Color.argb(95, 240, 242, 246) : Color.argb(20, 255, 255, 255));
        int stroke = configured
                ? Color.argb(110, Color.red(badgeColor), Color.green(badgeColor), Color.blue(badgeColor))
                : (lightSurface ? Color.argb(30, 12, 12, 14) : Color.argb(32, 255, 255, 255));
        key.setBackground(pillDrawable(fill, stroke, 18));

        int iconSz = Math.round(dp(deckFullscreen ? 36 : 44));
        Bitmap customIcon = configured ? decodeBase64Bitmap(iconB64) : null;
        if (customIcon != null) {
            ImageView iv = new ImageView(this);
            iv.setImageBitmap(customIcon);
            iv.setScaleType(ImageView.ScaleType.CENTER_CROP);
            final float rPx = dp(10);
            iv.setClipToOutline(true);
            iv.setOutlineProvider(new ViewOutlineProvider() {
                @Override public void getOutline(View v, Outline o) { o.setRoundRect(0, 0, v.getWidth(), v.getHeight(), rPx); }
            });
            LinearLayout.LayoutParams bLp = new LinearLayout.LayoutParams(iconSz, iconSz);
            bLp.bottomMargin = Math.round(dp(deckFullscreen ? 4 : 7));
            key.addView(iv, bLp);
        } else {
            IconView badge = new IconView(this, iconGlyph,
                    deckFullscreen ? 21f : 23f, Color.WHITE);
            badge.setBackground(pillDrawable(
                    configured ? badgeColor : Color.argb(32, 150, 160, 176),
                    Color.argb(56, 255, 255, 255), 12));
            LinearLayout.LayoutParams bLp = new LinearLayout.LayoutParams(iconSz, iconSz);
            bLp.bottomMargin = Math.round(dp(deckFullscreen ? 4 : 7));
            key.addView(badge, bLp);
        }

        TextView tv = new TextView(this);
        tv.setText(label);
        Type.style(tv, deckFullscreen ? 10.5f : 11f,
                configured ? Type.MEDIUM : Type.REGULAR, 0.01f);
        tv.setSingleLine(true);
        tv.setEllipsize(android.text.TextUtils.TruncateAt.END);
        tv.setGravity(Gravity.CENTER);
        tv.setTextColor(configured
                ? (lightSurface ? Color.rgb(16, 18, 22) : Color.WHITE)
                : (lightSurface ? Color.rgb(110, 115, 125) : Color.argb(145, 210, 218, 228)));
        key.addView(tv);

        attachPressFeedback(key);
        key.setOnClickListener(v -> onTap.run());

        GridLayout.LayoutParams glp = new GridLayout.LayoutParams();
        glp.width = 0;
        glp.columnSpec = GridLayout.spec(GridLayout.UNDEFINED, 1f);
        glp.height = Math.round(dp(deckFullscreen ? 88 : 100));
        int m = Math.round(dp(deckFullscreen ? 4 : 5));
        glp.setMargins(m, m, m, m);
        key.setLayoutParams(glp);
        return key;
    }

    private void rebuildAppsGrid() {
        appsGrid.removeAllViews();
        int[] palette = {
                Color.rgb(43, 180, 234), Color.rgb(122, 92, 245), Color.rgb(48, 209, 88),
                Color.rgb(255, 149, 0), Color.rgb(255, 69, 98), Color.rgb(10, 132, 255)
        };
        String[] glyphs = {Icons.GAMEPAD, Icons.GRID, Icons.FILM, Icons.MUSIC, Icons.PRESENT, Icons.MONITOR};
        for (int i = 0; i < 6; i++) {
            final int slotIdx = i;
            PinnedDeckClient.AppSlot slot = i < lastState.apps.size() ? lastState.apps.get(i) : null;
            boolean cfg = slot != null && slot.configured;
            String label = cfg ? slot.label : ("Slot " + (i + 1));
            String glyph = glyphs[i];
            String iconB64 = cfg ? slot.iconB64 : "";
            appsGrid.addView(makeStreamDeckKey(glyph, iconB64, label, palette[i % palette.length], cfg, () -> {
                if (cfg) sendAsync(() -> client.launchAppSlot(slotIdx));
                else showAddAppDialog();
            }));
        }
        // In portrait mode show built-in quick actions row; in landscape fullscreen they live in the right sidebar (zero scroll!)
        if (!deckFullscreen) {
            appsGrid.addView(makeStreamDeckKey(lastState.micMuted ? Icons.MIC : Icons.MIC_OFF,
                    "", lastState.micMuted ? "Unmute mic" : "Mute mic",
                    Color.rgb(214, 66, 82), true, () -> sendAsync(() -> client.sendModeAction("mic"))));
            appsGrid.addView(makeStreamDeckKey(Icons.CAMERA, "", "Screenshot",
                    Color.rgb(56, 148, 226), true, () -> sendAsync(() -> client.sendModeAction("screenshot"))));
            appsGrid.addView(makeStreamDeckKey(lastState.muted ? Icons.VOLUME : Icons.VOLUME_OFF,
                    "", lastState.muted ? "Unmute audio" : "Mute audio",
                    Color.rgb(230, 156, 48), true, () -> sendAsync(() -> client.sendMediaAction("a=mute"))));
        }
        if (btnSideAudioMute != null) {
            btnSideAudioMute.setContent(lastState.muted ? Icons.VOLUME_OFF : Icons.VOLUME,
                    lastState.muted ? "Unmute audio" : "Mute audio");
        }
        if (btnSideMicMute != null) {
            btnSideMicMute.setContent(lastState.micMuted ? Icons.MIC : Icons.MIC_OFF,
                    lastState.micMuted ? "Unmute mic" : "Mute mic");
        }
    }

    private void showAddAppDialog() {
        LinearLayout box = new LinearLayout(this);
        box.setOrientation(LinearLayout.VERTICAL);
        box.setPadding(Math.round(dp(18)), Math.round(dp(12)), Math.round(dp(18)), Math.round(dp(6)));
        final EditText etLabel = new EditText(this);
        etLabel.setHint("Display Name (e.g. VS Code)");
        final EditText etPath = new EditText(this);
        etPath.setHint("Executable or URL (e.g. code or notepad.exe)");
        box.addView(etLabel);
        box.addView(etPath);
        new AlertDialog.Builder(this)
                .setTitle("Pin App to PC Launcher")
                .setView(box)
                .setPositiveButton("Add", (d, w) -> {
                    final String l = etLabel.getText().toString().trim();
                    final String p = etPath.getText().toString().trim();
                    if (!p.isEmpty()) sendAsync(() -> client.addAppSlot(l, p));
                })
                .setNegativeButton("Cancel", null)
                .show();
    }

    private void buildTabModes() {
        tabModes = new LinearLayout(this);
        tabModes.setOrientation(LinearLayout.VERTICAL);

        // Signature NotchPixel Deck frosted 4-way segmented pill: [ Game | Present | Movie | Work ]
        modeSegContainer = new LinearLayout(this);
        modeSegContainer.setOrientation(LinearLayout.HORIZONTAL);
        modeSegContainer.setBackground(pillDrawable(Color.argb(38, 255, 255, 255), Color.argb(46, 255, 255, 255), 16));
        modeSegContainer.setPadding(Math.round(dp(4)), Math.round(dp(4)), Math.round(dp(4)), Math.round(dp(4)));
        String[] modes = {"Game", "Present", "Movie", "Work"};
        for (int i = 0; i < 4; i++) {
            final int idx = i;
            Button b = makeActionBtn(modes[i], Color.TRANSPARENT, Color.WHITE);
            b.setTextSize(12.5f);
            b.setPadding(Math.round(dp(4)), Math.round(dp(9)), Math.round(dp(4)), Math.round(dp(9)));
            b.setOnClickListener(v -> switchModeSub(idx));
            modeSubBtns[i] = b;
            modeSegContainer.addView(b, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));
        }
        LinearLayout.LayoutParams segLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        segLp.bottomMargin = Math.round(dp(14));
        tabModes.addView(modeSegContainer, segLp);

        modeSubHost = new FrameLayout(this);
        tabModes.addView(modeSubHost);
        switchModeSub(0);
    }

    private IconButtonView makeDeckTile(String icon, String label) {
        IconButtonView tile = makeIconButton(icon, label, IconButtonView.ICON_LABEL_VERTICAL, ROLE_NEUTRAL);
        tile.setRadiusDp(18f);
        tile.setIconSizeDp(21f);
        tile.setLabelSizeSp(11.5f);
        tile.setGapDp(8f);
        tile.setMinHeightDp(88f);
        tile.setPaddingDp(8f);
        return tile;
    }

    private void addDeckTile(GridLayout grid, IconButtonView tile) {
        GridLayout.LayoutParams glp = new GridLayout.LayoutParams();
        glp.width = 0;
        glp.columnSpec = GridLayout.spec(GridLayout.UNDEFINED, 1f);
        glp.height = Math.round(dp(94));
        int m = Math.round(dp(5));
        glp.setMargins(m, m, m, m);
        grid.addView(tile, glp);
    }

    private void switchModeSub(int idx) {
        activeModeSub = idx;
        int activeSegBg = lightSurface ? Color.rgb(18, 20, 26) : Color.argb(66, 255, 255, 255);
        int activeSegInk = Color.WHITE;
        for (int i = 0; i < 4; i++) {
            boolean sel = i == idx;
            modeSubBtns[i].setBackground(pillDrawable(
                    sel ? activeSegBg : Color.TRANSPARENT, Color.TRANSPARENT, 12));
            modeSubBtns[i].setTextColor(sel ? activeSegInk : mutedInk());
        }
        modeSubHost.removeAllViews();
        btnGameRecord = null;
        tvRecTimer = null;
        tvPresentTimer = null;

        LinearLayout wrap = new LinearLayout(this);
        wrap.setOrientation(LinearLayout.VERTICAL);

        if (idx == 0) {
            // Game mode: 3x2 borderless frosted action tiles matching screenshot 5
            GridLayout grid = new GridLayout(this);
            grid.setColumnCount(3);
            grid.setUseDefaultMargins(false);

            IconButtonView gameBar = makeDeckTile(Icons.GAMEPAD, "Game Bar");
            gameBar.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("gamebar")));
            addDeckTile(grid, gameBar);

            IconButtonView shot = makeDeckTile(Icons.CAMERA, "Screenshot");
            shot.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("screenshot")));
            addDeckTile(grid, shot);

            IconButtonView saveClip = makeDeckTile(Icons.FILE, "Save clip");
            saveClip.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("clip")));
            addDeckTile(grid, saveClip);

            btnGameRecord = makeDeckTile(Icons.RECORD,
                    lastState.recording ? ("Stop " + fmtSec(lastState.recordingSec)) : "Record");
            btnGameRecord.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("record")));
            if (lastState.recording) {
                btnGameRecord.setTokens(Color.argb(120, 212, 66, 66), Color.argb(86, 255, 130, 130), Color.rgb(255, 138, 132));
            }
            addDeckTile(grid, btnGameRecord);

            IconButtonView switchTask = makeDeckTile(Icons.MONITOR, "Switch");
            switchTask.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("switch")));
            addDeckTile(grid, switchTask);

            IconButtonView micTile = makeDeckTile(Icons.MIC_OFF, "Mic");
            micTile.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("mic")));
            addDeckTile(grid, micTile);

            wrap.addView(grid);
        } else if (idx == 1) {
            // Present / slideshow clicker matching screenshot 4:
            // Huge centered 00:00 timer -> wide frosted "> Next slide" hero card -> 4-tile bottom row
            tvPresentTimer = new TextView(this);
            long el = presentingActive ? (System.currentTimeMillis() - presentStartMs) / 1000L : 0L;
            tvPresentTimer.setText(String.format(Locale.US, "%02d:%02d", el / 60L, el % 60L));
            Type.numeric(tvPresentTimer, 42f);
            tvPresentTimer.setGravity(Gravity.CENTER);
            tvPresentTimer.setTextColor(surfaceInk());
            tvPresentTimer.setPadding(0, Math.round(dp(10)), 0, Math.round(dp(16)));
            wrap.addView(tvPresentTimer, new LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));

            IconButtonView nextHero = makeIconButton(Icons.CHEVRON_RIGHT, "Next slide",
                    IconButtonView.ICON_LABEL_VERTICAL, ROLE_NEUTRAL);
            nextHero.setRadiusDp(22f);
            nextHero.setIconSizeDp(30f);
            nextHero.setLabelSizeSp(13.5f);
            nextHero.setGapDp(18f);
            nextHero.setMinHeightDp(168f);
            nextHero.setPaddingDp(16f);
            nextHero.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("slide_next")));
            LinearLayout.LayoutParams nhLp = new LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT, Math.round(dp(168)));
            nhLp.bottomMargin = Math.round(dp(12));
            wrap.addView(nextHero, nhLp);

            LinearLayout row4 = new LinearLayout(this);
            row4.setOrientation(LinearLayout.HORIZONTAL);

            IconButtonView start = makeDeckTile(Icons.PLAY, "Start");
            start.setMinHeightDp(82f);
            start.setLabelSizeSp(10.5f);
            start.setOnActionListener(() -> {
                presentingActive = true;
                presentStartMs = System.currentTimeMillis();
                sendAsync(() -> client.sendModeAction("slide_start"));
            });

            IconButtonView back = makeDeckTile(Icons.CHEVRON_LEFT, "Back");
            back.setMinHeightDp(82f);
            back.setLabelSizeSp(10.5f);
            back.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("slide_prev")));

            IconButtonView black = makeDeckTile(Icons.MOON, "Black screen");
            black.setMinHeightDp(82f);
            black.setLabelSizeSp(10f);
            black.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("slide_black")));

            IconButtonView end = makeIconButton(Icons.CLOSE, "End", IconButtonView.ICON_LABEL_VERTICAL, ROLE_DANGER);
            end.setRadiusDp(18f);
            end.setIconSizeDp(20f);
            end.setLabelSizeSp(10.5f);
            end.setGapDp(8f);
            end.setMinHeightDp(82f);
            end.setPaddingDp(6f);
            end.setOnActionListener(() -> {
                presentingActive = false;
                sendAsync(() -> client.sendModeAction("slide_end"));
            });

            IconButtonView[] four = {start, back, black, end};
            for (int i = 0; i < 4; i++) {
                LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(0, Math.round(dp(84)), 1f);
                if (i < 3) lp.rightMargin = Math.round(dp(8));
                row4.addView(four[i], lp);
            }
            wrap.addView(row4);
        } else if (idx == 2) {
            // Movie mode
            GridLayout grid = new GridLayout(this);
            grid.setColumnCount(2);
            grid.setUseDefaultMargins(false);

            IconButtonView play = makeDeckTile(Icons.PLAY, "Play / pause");
            play.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("movie_play")));
            addDeckTile(grid, play);

            IconButtonView full = makeDeckTile(Icons.EXPAND, "Fullscreen");
            full.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("movie_full")));
            addDeckTile(grid, full);

            IconButtonView rewind = makeDeckTile(Icons.PREV, "Back 10s");
            rewind.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("movie_back")));
            addDeckTile(grid, rewind);

            IconButtonView forward = makeDeckTile(Icons.NEXT, "Forward 10s");
            forward.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("movie_fwd")));
            addDeckTile(grid, forward);

            IconButtonView mute = makeDeckTile(Icons.VOLUME_OFF, "Mute audio");
            mute.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("movie_mute")));
            addDeckTile(grid, mute);

            wrap.addView(grid);
        } else {
            // Work mode
            GridLayout grid = new GridLayout(this);
            grid.setColumnCount(2);
            grid.setUseDefaultMargins(false);

            IconButtonView copy = makeDeckTile(Icons.COPY, "Copy");
            copy.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("work_copy")));
            addDeckTile(grid, copy);

            IconButtonView paste = makeDeckTile(Icons.PASTE, "Paste");
            paste.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("work_paste")));
            addDeckTile(grid, paste);

            IconButtonView undo = makeDeckTile(Icons.UNDO, "Undo");
            undo.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("work_undo")));
            addDeckTile(grid, undo);

            IconButtonView shot = makeDeckTile(Icons.CAMERA, "Screenshot");
            shot.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("screenshot")));
            addDeckTile(grid, shot);

            IconButtonView mic = makeDeckTile(Icons.MIC_OFF, "Mute mic");
            mic.setOnActionListener(() -> sendAsync(() -> client.sendModeAction("mic")));
            addDeckTile(grid, mic);

            wrap.addView(grid);
        }
        modeSubHost.addView(wrap);
    }

    private void buildTabPc() {
        tabPc = new LinearLayout(this);
        tabPc.setOrientation(LinearLayout.VERTICAL);

        // Bold PC name heading matching screenshot 6 ("Desk PC")
        tvPcHeading = new TextView(this);
        tvPcHeading.setText(store.isPaired() ? store.getPcName() : "Desk PC");
        Type.style(tvPcHeading, 22f, Type.SEMIBOLD, -0.022f);
        tvPcHeading.setTextColor(surfaceInk());
        tvPcHeading.setPadding(Math.round(dp(2)), Math.round(dp(2)), 0, Math.round(dp(12)));
        tabPc.addView(tvPcHeading);

        // 3 Frosted stat cards (45% CPU | 63% GPU · 61°C | 47% RAM)
        LinearLayout statRow = new LinearLayout(this);
        statRow.setOrientation(LinearLayout.HORIZONTAL);
        cardCpu = new LiquidStatCardView(this, "CPU", Color.rgb(43, 228, 234));
        cardGpu = new LiquidStatCardView(this, "GPU", Color.rgb(120, 175, 255));
        cardRam = new LiquidStatCardView(this, "RAM", Color.rgb(168, 130, 255));
        LinearLayout.LayoutParams sLp1 = new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f);
        sLp1.rightMargin = Math.round(dp(8));
        LinearLayout.LayoutParams sLp2 = new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f);
        sLp2.rightMargin = Math.round(dp(8));
        statRow.addView(cardCpu, sLp1);
        statRow.addView(cardGpu, sLp2);
        statRow.addView(cardRam, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));
        LinearLayout.LayoutParams rowLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        rowLp.bottomMargin = Math.round(dp(16));
        tabPc.addView(statRow, rowLp);

        // Power section label + 2x2 tall frosted tile grid (Lock, Sleep, Restart, Shut down)
        TextView pTitle = new TextView(this);
        pTitle.setText("Power");
        Type.caption(pTitle);
        pTitle.setTextColor(mutedInk());
        pTitle.setPadding(Math.round(dp(2)), 0, 0, Math.round(dp(8)));
        tabPc.addView(pTitle);

        LinearLayout pRow1 = new LinearLayout(this);
        pRow1.setOrientation(LinearLayout.HORIZONTAL);
        IconButtonView btnLock = makeIconButton(Icons.LOCK, "Lock",
                IconButtonView.ICON_LABEL_VERTICAL, ROLE_NEUTRAL);
        btnLock.setRadiusDp(18f);
        btnLock.setIconSizeDp(20f);
        btnLock.setLabelSizeSp(12f);
        btnLock.setGapDp(10f);
        btnLock.setMinHeightDp(88f);
        btnLock.setOnActionListener(() -> sendAsync(() -> client.sendPowerAction("lock")));

        btnSleep = new HoldPowerButton(this, "Sleep", Color.WHITE, () -> sendAsync(() -> client.sendPowerAction("sleep")));
        btnSleep.setIcon(Icons.MOON);

        LinearLayout.LayoutParams p1a = new LinearLayout.LayoutParams(0, Math.round(dp(88)), 1f);
        p1a.rightMargin = Math.round(dp(8));
        pRow1.addView(btnLock, p1a);
        pRow1.addView(btnSleep, new LinearLayout.LayoutParams(0, Math.round(dp(88)), 1f));
        LinearLayout.LayoutParams pRow1Lp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        pRow1Lp.bottomMargin = Math.round(dp(8));
        tabPc.addView(pRow1, pRow1Lp);

        LinearLayout pRow2 = new LinearLayout(this);
        pRow2.setOrientation(LinearLayout.HORIZONTAL);
        btnRestart = new HoldPowerButton(this, "Restart", Color.rgb(245, 158, 11), () -> sendAsync(() -> client.sendPowerAction("restart")));
        btnRestart.setIcon(Icons.RESTART);
        btnShutdown = new HoldPowerButton(this, "Shut down", Color.rgb(248, 113, 113), () -> sendAsync(() -> client.sendPowerAction("shutdown")));
        btnShutdown.setIcon(Icons.POWER);
        LinearLayout.LayoutParams p2a = new LinearLayout.LayoutParams(0, Math.round(dp(88)), 1f);
        p2a.rightMargin = Math.round(dp(8));
        pRow2.addView(btnRestart, p2a);
        pRow2.addView(btnShutdown, new LinearLayout.LayoutParams(0, Math.round(dp(88)), 1f));
        tabPc.addView(pRow2);

        TextView pWarn = new TextView(this);
        pWarn.setText("Restart and Shut down wait 30 seconds on the PC, so you can save your work. Hold to use them.");
        Type.caption(pWarn);
        pWarn.setTextColor(mutedInk());
        pWarn.setLineSpacing(dp(2), 1f);
        pWarn.setPadding(Math.round(dp(2)), Math.round(dp(8)), Math.round(dp(2)), Math.round(dp(14)));
        tabPc.addView(pWarn);

        // Look section (exact 4-way frosted pill: Frosted | Auto | Dark | Light)
        TextView tvLook = new TextView(this);
        tvLook.setText("Look");
        Type.caption(tvLook);
        tvLook.setTextColor(mutedInk());
        tvLook.setPadding(Math.round(dp(2)), 0, 0, Math.round(dp(8)));
        tabPc.addView(tvLook);

        LinearLayout lookRow = new LinearLayout(this);
        lookRow.setOrientation(LinearLayout.HORIZONTAL);
        lookRow.setBackground(pillDrawable(Color.argb(38, 255, 255, 255), Color.argb(46, 255, 255, 255), 16));
        lookRow.setPadding(Math.round(dp(4)), Math.round(dp(4)), Math.round(dp(4)), Math.round(dp(4)));
        String[] looks = {"Frosted", "Auto", "Dark", "Light"};
        for (int i = 0; i < 4; i++) {
            final String lm = looks[i];
            Button b = makeActionBtn(lm, Color.TRANSPARENT, surfaceInk());
            b.setTextSize(12f);
            b.setPadding(Math.round(dp(4)), Math.round(dp(9)), Math.round(dp(4)), Math.round(dp(9)));
            b.setOnClickListener(v -> { store.setLookMode(lm); applyLookTheme(); });
            lookButtons[i] = b;
            lookRow.addView(b, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));
        }
        tabPc.addView(lookRow);

        TextView tvLookHint = new TextView(this);
        tvLookHint.setText("Frosted shows what's playing behind the deck. Auto follows your phone's dark mode.");
        Type.caption(tvLookHint);
        tvLookHint.setTextColor(mutedInk());
        tvLookHint.setLineSpacing(dp(2), 1f);
        tvLookHint.setPadding(Math.round(dp(2)), Math.round(dp(8)), Math.round(dp(2)), Math.round(dp(14)));
        tabPc.addView(tvLookHint);

        // Red-tinted frosted "Forget this PC on this phone" button matching screenshot 6
        IconButtonView btnForget = makeIconButton(Icons.CLOSE, "Forget this PC on this phone",
                IconButtonView.ICON_LABEL_HORIZONTAL, ROLE_DANGER);
        btnForget.setRadiusDp(16f);
        btnForget.setIconSizeDp(14f);
        btnForget.setLabelSizeSp(12.5f);
        btnForget.setMinHeightDp(48f);
        btnForget.setOnActionListener(() -> new AlertDialog.Builder(this)
                .setTitle("Forget paired PC?")
                .setMessage("Notifies the PC to unpair this device and removes encrypted Keystore token and pinned PC certificate fingerprint from this phone.")
                .setPositiveButton("Forget PC", (d, w) -> {
                    tvPairedSummary.setText("Unpairing from PC...");
                    cmdExecutor.execute(() -> {
                        client.unpairWithPc();
                        runOnUiThread(() -> {
                            store.forgetPc();
                            deviceRevoked = false;
                            DeckMediaNotificationService.stopService(MainActivity.this);
                            applyDisconnectedState("Paired PC forgotten on this phone.");
                        });
                    });
                })
                .setNegativeButton("Cancel", null)
                .show());
        LinearLayout.LayoutParams fgLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        fgLp.bottomMargin = Math.round(dp(16));
        tabPc.addView(btnForget, fgLp);

        // Wake-on-LAN & Extra Synced PC Tools below on scroll
        LinearLayout syncCard = makeCardContainer();
        IconButtonView btnWake = makeIconButton(Icons.POWER, "Wake PC (Wake-on-LAN)",
                IconButtonView.ICON_LABEL_HORIZONTAL, ROLE_PRIMARY);
        btnWake.setIconSizeDp(16f);
        btnWake.setLabelSizeSp(12.5f);
        btnWake.setMinHeightDp(44f);
        btnWake.setOnActionListener(() -> cmdExecutor.execute(() -> {
            boolean udpOk = client.sendWakeUdp();
            boolean wolOk = WakeOnLanSender.sendMagicPacket(store.getMacAddress());
            boolean ok = udpOk || wolOk;
            runOnUiThread(() -> Toast.makeText(this,
                    ok ? "Wake signal sent to PC" : "Pair with your PC first",
                    Toast.LENGTH_SHORT).show());
        }));
        LinearLayout.LayoutParams wkLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        wkLp.bottomMargin = Math.round(dp(12));
        syncCard.addView(btnWake, wkLp);

        TextView tvShelfHdr = new TextView(this);
        tvShelfHdr.setText("PC Shelf");
        Type.headline(tvShelfHdr);
        tvShelfHdr.setTextColor(surfaceInk());
        tvShelfHdr.setPadding(0, 0, 0, Math.round(dp(8)));
        syncCard.addView(tvShelfHdr);

        shelfListBox = new LinearLayout(this);
        shelfListBox.setOrientation(LinearLayout.VERTICAL);
        syncCard.addView(shelfListBox);

        TextView tvClipHdr = new TextView(this);
        tvClipHdr.setText("PC Clipboard · tap to copy");
        Type.headline(tvClipHdr);
        tvClipHdr.setTextColor(surfaceInk());
        tvClipHdr.setPadding(0, Math.round(dp(14)), 0, Math.round(dp(8)));
        syncCard.addView(tvClipHdr);

        clipListBox = new LinearLayout(this);
        clipListBox.setOrientation(LinearLayout.VERTICAL);
        syncCard.addView(clipListBox);

        LinearLayout todoHdrRow = new LinearLayout(this);
        todoHdrRow.setOrientation(LinearLayout.HORIZONTAL);
        todoHdrRow.setGravity(Gravity.CENTER_VERTICAL);
        todoHdrRow.setPadding(0, Math.round(dp(12)), 0, Math.round(dp(6)));
        TextView tvTodoHdr = new TextView(this);
        tvTodoHdr.setText("PC To-Do");
        Type.headline(tvTodoHdr);
        tvTodoHdr.setTextColor(surfaceInk());
        todoHdrRow.addView(tvTodoHdr, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));

        IconButtonView btnAddTodo = makeIconButton(Icons.PLUS, "Add",
                IconButtonView.ICON_LABEL_HORIZONTAL, ROLE_NEUTRAL);
        btnAddTodo.setIconSizeDp(13f);
        btnAddTodo.setGapDp(5f);
        btnAddTodo.setLabelSizeSp(11f);
        btnAddTodo.setPaddingDp(9f);
        btnAddTodo.setMinHeightDp(32f);
        btnAddTodo.setOnActionListener(() -> {
            EditText et = new EditText(this);
            et.setHint("New task for PC To-Do...");
            new AlertDialog.Builder(this)
                    .setTitle("Add PC To-Do")
                    .setView(et)
                    .setPositiveButton("Add", (d, w) -> {
                        String txt = et.getText().toString().trim();
                        if (!txt.isEmpty()) sendAsync(() -> client.addTodo(txt));
                    })
                    .setNegativeButton("Cancel", null)
                    .show();
        });
        todoHdrRow.addView(btnAddTodo);
        syncCard.addView(todoHdrRow);

        todoListBox = new LinearLayout(this);
        todoListBox.setOrientation(LinearLayout.VERTICAL);
        syncCard.addView(todoListBox);
        tabPc.addView(syncCard);

        LinearLayout prefCard = makeCardContainer();
        TextView tvGrad = new TextView(this);
        tvGrad.setText("Background tint");
        Type.caption(tvGrad);
        tvGrad.setTextColor(mutedInk());
        tvGrad.setPadding(0, Math.round(dp(2)), 0, 0);
        prefCard.addView(tvGrad);

        LinearLayout gradRow = new LinearLayout(this);
        gradRow.setOrientation(LinearLayout.HORIZONTAL);
        gradRow.setPadding(0, Math.round(dp(6)), 0, Math.round(dp(10)));
        String[] grads = {"None", "Midnight", "Crimson", "Aurora", "Emerald"};
        for (int i = 0; i < 5; i++) {
            final String gp = grads[i];
            Button b = makeActionBtn(gp, neutralFill(), surfaceInk());
            b.setTextSize(10.5f);
            b.setPadding(Math.round(dp(2)), Math.round(dp(8)), Math.round(dp(2)), Math.round(dp(8)));
            b.setOnClickListener(v -> { store.setGradientPreset(gp); applyLookTheme(); });
            gradientButtons[i] = b;
            LinearLayout.LayoutParams gLp = new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f);
            if (i < 4) gLp.rightMargin = Math.round(dp(4));
            gradRow.addView(b, gLp);
        }
        prefCard.addView(gradRow);

        swMediaNotif = new LiquidToggleView(this);
        swMediaNotif.setChecked(store.isMediaNotifEnabled());
        swMediaNotif.setOnCheckedChangeListener(on -> {
            store.setMediaNotifEnabled(on);
            if (!on) DeckMediaNotificationService.stopService(this);
        });
        prefCard.addView(makeLiquidToggleRow("Lock-screen media notification", swMediaNotif));

        swAudioWave = new LiquidToggleView(this);
        swAudioWave.setChecked(store.isAudioWaveEnabled());
        swAudioWave.setOnCheckedChangeListener(on -> {
            store.setAudioWaveEnabled(on);
            updateAudioWaveVisibility();
        });
        prefCard.addView(makeLiquidToggleRow("Smooth audio wave backdrop (Now)", swAudioWave));

        swSyncMusicColor = new LiquidToggleView(this);
        swSyncMusicColor.setChecked(store.isSyncMusicColorEnabled());
        swSyncMusicColor.setOnCheckedChangeListener(on -> {
            store.setSyncMusicColorEnabled(on);
            applyLookTheme();
        });
        prefCard.addView(makeLiquidToggleRow("Reflect playing music color", swSyncMusicColor));

        LiquidToggleView swPhoneNotif = new LiquidToggleView(this);
        swPhoneNotif.setChecked(store.isPhoneNotifMirrorEnabled());
        swPhoneNotif.setOnCheckedChangeListener(on -> store.setPhoneNotifMirrorEnabled(on));
        prefCard.addView(makeLiquidToggleRow("Mirror phone notifications to PC notch", swPhoneNotif));
        TextView tvNotifNote = new TextView(this);
        tvNotifNote.setText("Verification codes always appear on your PC notch even when phone notification mirroring is off.");
        Type.caption(tvNotifNote);
        tvNotifNote.setTextColor(mutedInk());
        tvNotifNote.setPadding(0, 0, 0, Math.round(dp(6)));
        prefCard.addView(tvNotifNote);

        tvPairedSummary = new TextView(this);
        tvPairedSummary.setTextSize(12f);
        tvPairedSummary.setPadding(0, Math.round(dp(10)), 0, Math.round(dp(8)));
        prefCard.addView(tvPairedSummary);

        tvPcTabNotice = new TextView(this);
        tvPcTabNotice.setTextSize(12f);
        tvPcTabNotice.setTextColor(Color.rgb(43, 228, 234));
        prefCard.addView(tvPcTabNotice);

        tabPc.addView(prefCard);

        // Auto Verification Code Relay Card (All Emails + SMS -> PC Notch, zero login required)
        LinearLayout otpCard = makeCardContainer();
        TextView tvOtpTitle = new TextView(this);
        tvOtpTitle.setText("Verification Codes (SMS & All Emails)");
        Type.style(tvOtpTitle, 14f, Type.SEMIBOLD, -0.01f);
        tvOtpTitle.setTextColor(surfaceInk());
        tvOtpTitle.setPadding(0, 0, 0, Math.round(dp(6)));
        otpCard.addView(tvOtpTitle);

        tvOtpStatus = new TextView(this);
        tvOtpStatus.setTextSize(12.5f);
        tvOtpStatus.setPadding(0, 0, 0, Math.round(dp(10)));
        otpCard.addView(tvOtpStatus);

        LinearLayout otpBtnRow = new LinearLayout(this);
        otpBtnRow.setOrientation(LinearLayout.HORIZONTAL);

        btnOtpEnable = new TextView(this);
        btnOtpEnable.setGravity(Gravity.CENTER);
        btnOtpEnable.setPadding(Math.round(dp(14)), Math.round(dp(10)), Math.round(dp(14)), Math.round(dp(10)));
        Type.style(btnOtpEnable, 12.5f, Type.SEMIBOLD, 0f);
        btnOtpEnable.setOnClickListener(v -> {
            if (!OtpNotificationListenerService.isEnabled(this)) {
                new AlertDialog.Builder(this)
                        .setTitle("Enable Notification & Code Sync")
                        .setMessage("Android hides 'Allow restricted settings' until you tap OpenPixel Deck in Notification Access first.\n\n"
                                + "Follow these 3 quick steps:\n"
                                + "1. Tap '1. Notification Access' below → tap OpenPixel Deck (dismiss the 'Restricted setting' popup).\n"
                                + "2. Come back and tap '2. App Info' → scroll to the very bottom (Android 15/16 & Samsung) OR tap the top-right ⋮ menu (Android 13/14) → enable 'Allow restricted settings'.\n"
                                + "3. Tap '1. Notification Access' again and switch OpenPixel Deck ON.")
                        .setPositiveButton("1. Notification Access", (d, w) -> {
                            try {
                                startActivity(new Intent(android.provider.Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS));
                            } catch (Exception ignored) { }
                        })
                        .setNeutralButton("2. App Info", (d, w) -> {
                            try {
                                Intent appInfo = new Intent(android.provider.Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                                        android.net.Uri.fromParts("package", getPackageName(), null));
                                startActivity(appInfo);
                            } catch (Exception ignored) { }
                        })
                        .setNegativeButton("Cancel", null)
                        .show();
            } else {
                OtpNotificationListenerService.syncExistingNotifications(this, true);
                Toast.makeText(this, "Syncing phone notifications & codes to PC notch...", Toast.LENGTH_SHORT).show();
            }
        });
        LinearLayout.LayoutParams eLp = new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f);
        eLp.rightMargin = Math.round(dp(8));
        otpBtnRow.addView(btnOtpEnable, eLp);

        TextView btnOtpTest = new TextView(this);
        btnOtpTest.setText("Send Test Code");
        btnOtpTest.setGravity(Gravity.CENTER);
        btnOtpTest.setPadding(Math.round(dp(14)), Math.round(dp(10)), Math.round(dp(14)), Math.round(dp(10)));
        Type.style(btnOtpTest, 12.5f, Type.SEMIBOLD, 0f);
        btnOtpTest.setTextColor(surfaceInk());
        btnOtpTest.setBackground(pillDrawable(Color.argb(26, 255, 255, 255), Color.argb(38, 255, 255, 255), 14));
        btnOtpTest.setOnClickListener(v -> {
            if (!store.isPaired()) {
                Toast.makeText(this, "Pair with your Windows PC first", Toast.LENGTH_SHORT).show();
                return;
            }
            sendAsync(() -> {
                boolean ok = client.sendOtpCode("482910", "Google", "Gmail");
                runOnUiThread(() -> Toast.makeText(this,
                        ok ? "Test code 482910 sent to Notch!" : "Could not reach PC Notch",
                        Toast.LENGTH_SHORT).show());
            });
        });
        otpBtnRow.addView(btnOtpTest, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));
        otpCard.addView(otpBtnRow);

        tabPc.addView(otpCard);

        // Build version footer at the very end of the PC tab (shows "Dev Build #<num>" for dev builds)
        TextView tvVersionFooter = new TextView(this);
        tvVersionFooter.setText(com.openpixel.deck.BuildMeta.DISPLAY_LABEL);
        Type.style(tvVersionFooter, 11.5f, Type.MEDIUM, 0.02f);
        tvVersionFooter.setTextColor(mutedInk());
        tvVersionFooter.setGravity(Gravity.CENTER);
        LinearLayout.LayoutParams verLp = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        verLp.topMargin = Math.round(dp(18));
        verLp.bottomMargin = Math.round(dp(24));
        tabPc.addView(tvVersionFooter, verLp);

        refreshOtpRelayUi();
        refreshPairingSummary();
    }

    private void refreshOtpRelayUi() {
        if (tvOtpStatus == null || btnOtpEnable == null) return;
        boolean notifOn = OtpNotificationListenerService.isEnabled(this);
        if (notifOn) {
            tvOtpStatus.setText("Active · Automatically syncs phone notifications & SMS/email verification codes (including unread ones) straight to your PC notch.");
            tvOtpStatus.setTextColor(Color.rgb(48, 209, 88));
            btnOtpEnable.setText("Sync Now");
            btnOtpEnable.setTextColor(surfaceInk());
            btnOtpEnable.setBackground(pillDrawable(Color.argb(24, 48, 209, 88), Color.argb(72, 48, 209, 88), 14));
            OtpNotificationListenerService.syncExistingNotifications(this, false);
        } else {
            tvOtpStatus.setText("Off · Grant Notification Access once so OpenPixel automatically syncs phone notifications & verification codes to your PC notch.");
            tvOtpStatus.setTextColor(mutedInk());
            btnOtpEnable.setText("Enable Sync");
            btnOtpEnable.setTextColor(Color.rgb(12, 12, 14));
            btnOtpEnable.setBackground(pillDrawable(Color.rgb(239, 237, 232), Color.TRANSPARENT, 14));
        }
    }

    private void refreshPairingSummary() {
        if (btnQuickPair != null) {
            boolean paired = store.isPaired();
            btnQuickPair.setText(paired ? "Paired" : "Pair PC");
            btnQuickPair.setBackground(pillDrawable(
                    paired ? Color.argb(24, 255, 255, 255) : Color.rgb(239, 237, 232),
                    paired ? Color.argb(30, 255, 255, 255) : Color.TRANSPARENT,
                    16));
            btnQuickPair.setTextColor(paired ? Color.rgb(239, 237, 232) : Color.rgb(12, 12, 14));
        }
        String summary;
        if (store.isPaired()) {
            String fp = store.getCertFingerprint();
            String shortFp = fp.length() > 16 ? (fp.substring(0, 16) + "...") : fp;
            summary = "Paired: " + store.getPcName() + " (" + store.getPcIp() + ":" + store.getTlsPort()
                    + ")\nCert SHA-256: " + shortFp;
        } else {
            summary = "No paired Windows PC.";
        }
        // Re-setting this text every poll would relayout the PC tab once a second.
        if (summary.equals(lastPairingSig) && tvPairedSummary.length() > 0) return;
        lastPairingSig = summary;
        tvPairedSummary.setText(summary);
        Type.caption(tvPairedSummary);
        tvPairedSummary.setTextColor(mutedInk());
        tvPairedSummary.setLineSpacing(dp(2), 1f);
    }

    private void switchTab(int idx) {
        activeTab = idx;
        if (bottomTabBar != null) bottomTabBar.setSelectedTab(idx, true);
        View[] tabs = new View[]{tabNow, tabPad, tabApps, tabModes, tabPc};
        boolean reduced = Motion.reduced();
        for (int i = 0; i < tabs.length; i++) {
            boolean show = (i == idx);
            tabs[i].setVisibility(show ? View.VISIBLE : View.GONE);
            tabs[i].animate().cancel();
            if (show) {
                if (reduced) {
                    tabs[i].setAlpha(1f);
                } else {
                    tabs[i].setAlpha(0f);
                    tabs[i].animate().alpha(1f).setDuration(160).start();
                }
            }
        }
        // Switching tabs does not change the theme; only the wave layer needs a nudge.
        updateAudioWaveVisibility();
    }

    private static int parseHexColor(String hex, int fallback) {
        if (hex == null || hex.isEmpty()) return fallback;
        try { return Color.parseColor(hex); } catch (Exception ignored) { return fallback; }
    }

    private void applyLookTheme() {
        String look = store.getLookMode();
        // Sync theme automatically from Windows Notch when Look is "Frosted" or "Auto"
        boolean syncFromPc = "Frosted".equals(look) || "Auto".equals(look);
        if (syncFromPc && lastState != null && lastState.themeName != null && !lastState.themeName.isEmpty()) {
            lightSurface = lastState.themeIsLight;
            glassSurface = "Frosted".equals(look) || lastState.themeIsGlass;
            activeAccentColor = parseHexColor(lastState.themeAccentHex, Color.rgb(43, 228, 234));
        } else if ("Auto".equals(look)) {
            int night = getResources().getConfiguration().uiMode & Configuration.UI_MODE_NIGHT_MASK;
            lightSurface = (night != Configuration.UI_MODE_NIGHT_YES);
            glassSurface = true;
            activeAccentColor = Color.rgb(43, 228, 234);
        } else {
            lightSurface = "Light".equals(look);
            glassSurface = "Frosted".equals(look);
            activeAccentColor = Color.rgb(43, 228, 234);
        }
        // Reflect playing music color across the entire Android app when enabled
        if (store.isSyncMusicColorEnabled() && lastState != null && lastState.hasMedia
                && lastState.accentHex != null && !lastState.accentHex.isEmpty()) {
            activeAccentColor = parseHexColor(lastState.accentHex, activeAccentColor);
        }

        // Rich music-synced ambient backdrop across ALL tabs when Sync Music Color is on
        boolean hasMusicTint = store.isSyncMusicColorEnabled() && lastState != null && lastState.hasMedia
                && lastState.accentHex != null && !lastState.accentHex.isEmpty();
        int baseAccent = hasMusicTint
                ? parseHexColor(lastState.accentHex, activeAccentColor)
                : activeAccentColor;
        int r = Color.red(baseAccent), g = Color.green(baseAccent), b = Color.blue(baseAccent);

        // The backdrop is rebuilt only when its inputs actually change (not on every poll).
        String ambientSig = lightSurface + "|" + glassSurface + "|" + hasMusicTint + "|" + baseAccent
                + "|" + ambientBackdrop.getWidth() + "x" + ambientBackdrop.getHeight();
        if (!ambientSig.equals(lastAmbientSig)) {
            lastAmbientSig = ambientSig;

            if (lightSurface) {
                ambientBackdrop.setBackground(new GradientDrawable(
                        GradientDrawable.Orientation.TOP_BOTTOM,
                        new int[]{
                                Color.rgb(Math.min(255, 226 + r / 10), Math.min(255, 228 + g / 10),
                                        Math.min(255, 234 + b / 10)),
                                Color.rgb(244, 246, 250),
                                Color.rgb(233, 236, 243)
                        }));
            } else if (hasMusicTint) {
                // Smooth lush multi-stop gradient derived from the playing song/audio colors (not raw album image)
                ambientBackdrop.setBackground(new GradientDrawable(
                        GradientDrawable.Orientation.TL_BR,
                        new int[]{
                                Color.rgb(Math.min(255, 18 + (int) (r * 0.42f)),
                                        Math.min(255, 20 + (int) (g * 0.42f)),
                                        Math.min(255, 24 + (int) (b * 0.42f))),
                                Color.rgb(Math.min(255, 13 + (int) (r * 0.24f)),
                                        Math.min(255, 15 + (int) (g * 0.24f)),
                                        Math.min(255, 19 + (int) (b * 0.24f))),
                                Color.rgb(Math.min(255, 9 + (int) (r * 0.10f)),
                                        Math.min(255, 10 + (int) (g * 0.10f)),
                                        Math.min(255, 14 + (int) (b * 0.10f)))
                        }));
            } else if (glassSurface) {
                ambientBackdrop.setBackground(new GradientDrawable(
                        GradientDrawable.Orientation.TOP_BOTTOM,
                        new int[]{
                                Color.rgb(15 + r / 9, 17 + g / 9, 23 + b / 9),
                                Color.rgb(11 + r / 14, 13 + g / 14, 18 + b / 14),
                                Color.rgb(9, 10, 13)
                        }));
            } else {
                ambientBackdrop.setBackgroundColor(Color.rgb(10, 11, 14));
            }

            if (glassSurface) {
                float blurPx = (lastState != null && lastState.themeBlurRadius > 4)
                        ? lastState.themeBlurRadius * 1.1f : 18f;
                int tint = lightSurface ? Color.argb(18, 255, 255, 255) : Color.argb(22, 6, 8, 12);
                LiquidGlassHelper.applyBackdropLiquidEffect(ambientBackdrop, blurPx, dp(22), tint);
            } else {
                LiquidGlassHelper.clearEffect(ambientBackdrop);
            }
        }

        topPill.setBackground(pillDrawable(
                lightSurface ? Color.rgb(18, 20, 24) : Color.rgb(9, 10, 14),
                Color.argb(56, 255, 255, 255), 18));
        // Smooth multi-stop song-color gradient backdrop (never shows the raw album image)
        if (ambientArtBg != null) {
            ambientArtBg.setVisibility(View.GONE);
            ambientArtBg.setImageDrawable(null);
        }
        if (bottomTabBar != null) bottomTabBar.setStyle(glassSurface, lightSurface, activeAccentColor);
        for (LiquidGlassHelper.GlassContainer card : glassCards) {
            card.setGlassStyle(glassSurface, lightSurface, activeAccentColor);
        }
        String artSig = lightSurface + "|" + r + "|" + g + "|" + b;
        if (nowArtCard != null && !artSig.equals(lastArtCardSig)) {
            lastArtCardSig = artSig;
            int artFill = lightSurface
                    ? Color.argb(208, 226 + r / 10, 228 + g / 10, 232 + b / 10)
                    : Color.argb(188, 18 + r / 5, 20 + g / 5, 26 + b / 5);
            nowArtCard.setBackground(pillDrawable(artFill, Color.argb(38, 255, 255, 255), 24));
            if (ivNowIcon != null) {
                ivNowIcon.setColor(lightSurface
                        ? Color.argb(150, 40, 46, 58) : Color.argb(180, 236, 240, 246));
            }
        }

        int textMain = surfaceInk();
        int textMuted = mutedInk();
        tvTopStatus.setTextColor(Color.rgb(242, 241, 238));
        tvMediaApp.setTextColor(mutedInk());
        tvMediaTitle.setTextColor(textMain);
        tvMediaArtist.setTextColor(textMuted);
        tvMediaTime.setTextColor(textMuted);
        if (tvMediaDur != null) tvMediaDur.setTextColor(textMuted);
        if (tvPcHeading != null) tvPcHeading.setTextColor(textMain);
        tvVolLabel.setTextColor(textMuted);
        tvPairedSummary.setTextColor(textMuted);

        int activePill = lightSurface ? Color.rgb(16, 18, 22) : Color.argb(66, 255, 255, 255);
        int activeInk = Color.WHITE;
        String[] looks = {"Frosted", "Auto", "Dark", "Light"};
        for (int i = 0; i < 4; i++) {
            boolean sel = looks[i].equals(look);
            lookButtons[i].setBackground(pillDrawable(
                    sel ? activePill : Color.TRANSPARENT, Color.TRANSPARENT, 12));
            lookButtons[i].setTextColor(sel ? activeInk : textMuted);
        }

        String activeGrad = store.getGradientPreset();
        String[] grads = {"None", "Midnight", "Crimson", "Aurora", "Emerald"};
        for (int i = 0; i < 5; i++) {
            if (gradientButtons[i] == null) continue;
            boolean sel = grads[i].equals(activeGrad);
            gradientButtons[i].setBackground(pillDrawable(
                    sel ? activeAccentColor : neutralFill(), Color.TRANSPARENT, 10));
            gradientButtons[i].setTextColor(sel ? Color.rgb(10, 12, 16) : textMuted);
        }
        if (audioWaveBg != null) {
            if ("Midnight".equals(activeGrad)) {
                audioWaveBg.setCustomGradient(true, Color.rgb(14, 24, 58), Color.rgb(22, 16, 48), Color.rgb(8, 10, 18));
            } else if ("Crimson".equals(activeGrad)) {
                audioWaveBg.setCustomGradient(true, Color.rgb(62, 14, 26), Color.rgb(36, 12, 24), Color.rgb(12, 8, 12));
            } else if ("Aurora".equals(activeGrad)) {
                audioWaveBg.setCustomGradient(true, Color.rgb(14, 48, 56), Color.rgb(36, 18, 62), Color.rgb(10, 12, 20));
            } else if ("Emerald".equals(activeGrad)) {
                audioWaveBg.setCustomGradient(true, Color.rgb(12, 52, 38), Color.rgb(14, 34, 42), Color.rgb(8, 12, 14));
            } else {
                audioWaveBg.setCustomGradient(false, 0, 0, 0);
            }
        }

        cardCpu.setLightSurface(lightSurface);
        cardGpu.setLightSurface(lightSurface);
        cardRam.setLightSurface(lightSurface);
        if (nowCardCpu != null) nowCardCpu.setLightSurface(lightSurface);
        if (nowCardGpu != null) nowCardGpu.setLightSurface(lightSurface);
        if (nowCardRam != null) nowCardRam.setLightSurface(lightSurface);
        rebuildNowWidgets(lastState);
        btnSleep.setLightSurface(lightSurface);
        btnRestart.setLightSurface(lightSurface);
        btnShutdown.setLightSurface(lightSurface);
        if (sbSeek != null) sbSeek.setStyle(activeAccentColor, lightSurface);
        if (sbVolume != null) sbVolume.setStyle(activeAccentColor, lightSurface);
        if (swTrailToggle != null) swTrailToggle.setLightSurface(lightSurface);
        if (swHapticsToggle != null) swHapticsToggle.setLightSurface(lightSurface);
        if (swMediaNotif != null) swMediaNotif.setLightSurface(lightSurface);
        if (swAudioWave != null) swAudioWave.setLightSurface(lightSurface);
        if (swSyncMusicColor != null) swSyncMusicColor.setLightSurface(lightSurface);
        if (swTrailToggle != null) swTrailToggle.setAccentColor(activeAccentColor);
        if (swHapticsToggle != null) swHapticsToggle.setAccentColor(activeAccentColor);
        if (swMediaNotif != null) swMediaNotif.setAccentColor(activeAccentColor);
        if (swAudioWave != null) swAudioWave.setAccentColor(activeAccentColor);
        if (swSyncMusicColor != null) swSyncMusicColor.setAccentColor(activeAccentColor);
        applyChrome();
        padCanvas.setAccentColor(activeAccentColor);
        refreshPadPrefs();
        updateAudioWaveVisibility();
    }

    private void updateAudioWaveVisibility() {
        if (audioWaveBg == null) return;
        boolean showWave = activeTab == 0 && !deckFullscreen && store.isAudioWaveEnabled();
        int col = (lastState != null && lastState.hasMedia)
                ? parseHexColor(lastState.accentHex, activeAccentColor)
                : activeAccentColor;
        int lvl = lastState != null ? lastState.audioLevel : 0;
        boolean playing = lastState != null && (lastState.isPlaying || lvl > 8);
        audioWaveBg.setWaveState(col, lvl, playing, showWave);
    }

    private void rebuildShelfAndClipboard(PinnedDeckClient.PcState st) {
        if (shelfListBox == null || clipListBox == null) return;
        shelfListBox.removeAllViews();
        if (st.shelf.isEmpty()) {
            TextView empty = new TextView(this);
            empty.setText("No files on the PC shelf yet");
            Type.caption(empty);
            empty.setTextColor(mutedInk());
            shelfListBox.addView(empty);
        } else {
            for (PinnedDeckClient.ShelfItem sf : st.shelf) {
                shelfListBox.addView(makeShelfItemView(sf));
            }
        }

        clipListBox.removeAllViews();
        if (st.clipboard.isEmpty()) {
            TextView empty = new TextView(this);
            empty.setText("No PC clipboard history yet");
            Type.caption(empty);
            empty.setTextColor(mutedInk());
            clipListBox.addView(empty);
        } else {
            for (final PinnedDeckClient.ClipItem ci : st.clipboard) {
                View row = makeWidgetRow(ci.text.replace('\n', ' '),
                        ci.pinned ? Icons.BOOKMARK : Icons.CLIPBOARD, false);
                row.setOnClickListener(v -> {
                    try {
                        ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
                        if (cm != null) cm.setPrimaryClip(ClipData.newPlainText("OpenPixel", ci.text));
                        Toast.makeText(this, "Copied to phone clipboard", Toast.LENGTH_SHORT).show();
                    } catch (Exception ignored) {}
                });
                clipListBox.addView(row);
            }
        }
        if (todoListBox != null) {
            todoListBox.removeAllViews();
            if (st.todos.isEmpty()) {
                TextView empty = new TextView(this);
                empty.setText("No PC to-do items yet — tap Add");
                Type.caption(empty);
                empty.setTextColor(mutedInk());
                todoListBox.addView(empty);
            } else {
                for (final PinnedDeckClient.TodoItem ti : st.todos) {
                    View row = makeWidgetRow(ti.text,
                            ti.done ? Icons.CHECK_SQUARE : Icons.SQUARE, ti.done);
                    row.setOnClickListener(v -> sendAsync(() -> client.toggleTodo(ti.index)));
                    todoListBox.addView(row);
                }
            }
        }
    }

    private void setStatusDotStyle(int dotColor, String badgeText, int badgeBg, int badgeFg) {
        if (topStatusDot != null) {
            GradientDrawable oval = new GradientDrawable();
            oval.setShape(GradientDrawable.OVAL);
            oval.setColor(dotColor);
            topStatusDot.setBackground(oval);
        }
        if (tvTopBadge != null) {
            tvTopBadge.setText(badgeText);
            tvTopBadge.setTextColor(badgeFg);
            tvTopBadge.setBackground(pillDrawable(badgeBg, Color.TRANSPARENT, 10));
        }
    }

    private void applyStateToUi(PinnedDeckClient.PcState st, boolean connected) {
        lastState = st;
        tvBannerNotice.setVisibility(View.GONE);

        // Live theme sync from Windows Notch (only re-applies when theme or album color changes)
        String themeSig = st.themeName + "|" + st.themeIsLight + "|" + st.themeIsGlass + "|"
                + st.themeAccentHex + "|" + (st.hasMedia ? st.accentHex : "");
        if (!themeSig.equals(lastThemeSignature)) {
            lastThemeSignature = themeSig;
            applyLookTheme();
        }

        if (st.recording) {
            setStatusDotStyle(Color.rgb(255, 69, 58), "REC",
                    Color.TRANSPARENT, Color.TRANSPARENT);
            setTextIfChanged(tvTopStatus, "Recording " + fmtSec(st.recordingSec));
        } else {
            setStatusDotStyle(Color.rgb(56, 220, 244), "LIVE",
                    Color.TRANSPARENT, Color.TRANSPARENT);
            setTextIfChanged(tvTopStatus, st.pcName);
        }
        if (tvPcHeading != null && st.pcName != null && !st.pcName.isEmpty()) {
            setTextIfChanged(tvPcHeading, st.pcName);
        }

        if (st.hasMedia) {
            setTextIfChanged(tvMediaApp, st.mediaApp.isEmpty() ? "PC MEDIA" : st.mediaApp.toUpperCase(Locale.US));
            setTextIfChanged(tvMediaTitle, st.mediaTitle.isEmpty() ? "Playing" : st.mediaTitle);
            setTextIfChanged(tvMediaArtist, st.mediaArtist.isEmpty() ? "Windows media session" : st.mediaArtist);
            if (!isSeekingMedia) {
                int pct = st.durSec > 0 ? Math.min(100, Math.round(st.posSec * 100f / st.durSec)) : 0;
                sbSeek.setProgress(pct);
                setTextIfChanged(tvMediaTime, fmtSec(st.posSec));
                if (tvMediaDur != null) setTextIfChanged(tvMediaDur, fmtSec(st.durSec));
            }
            btnPlayPause.setIcon(st.isPlaying ? Icons.PAUSE : Icons.PLAY);
            if (ivNowArt != null && !st.albumArtB64.equals(lastArtB64)) {
                lastArtB64 = st.albumArtB64;
                Bitmap artBmp = decodeBase64Bitmap(st.albumArtB64);
                if (artBmp != null) {
                    ivNowArt.setImageBitmap(artBmp);
                    ivNowArt.setVisibility(View.VISIBLE);
                    ivNowIcon.setVisibility(View.GONE);
                } else {
                    ivNowArt.setVisibility(View.GONE);
                    ivNowIcon.setVisibility(View.VISIBLE);
                }
            }
        } else {
            setTextIfChanged(tvMediaApp, "Now playing on PC");
            setTextIfChanged(tvMediaTitle, "Nothing playing");
            setTextIfChanged(tvMediaArtist, "Play music or video on your PC");
            if (!isSeekingMedia) {
                sbSeek.setProgress(0);
                setTextIfChanged(tvMediaTime, "0:00");
                if (tvMediaDur != null) setTextIfChanged(tvMediaDur, "0:00");
            }
            btnPlayPause.setIcon(Icons.PLAY);
            if (ivNowArt != null && !lastArtB64.isEmpty()) {
                lastArtB64 = "";
                ivNowArt.setVisibility(View.GONE);
                ivNowIcon.setVisibility(View.VISIBLE);
                if (ambientArtBg != null) ambientArtBg.setVisibility(View.GONE);
            }
        }
        updateAudioWaveVisibility();

        if (!isDraggingVolume) {
            setTextIfChanged(tvVolLabel, st.muted ? "0" : String.valueOf(st.volume));
            sbVolume.setProgress(st.volume);
        }
        btnMuteVol.setIcon(st.muted ? Icons.VOLUME_OFF : Icons.VOLUME);
        btnMuteMic.setText(st.micMuted ? "Mic: Muted" : "Mic: Active");

        cardCpu.updateMetric(st.cpu, st.cpuTempAvailable, st.cpuTempC);
        cardGpu.updateMetric(st.gpu, st.gpuTempAvailable, st.gpuTempC);
        cardRam.updateMetric(st.ram, false, 0);
        if (nowCardCpu != null) nowCardCpu.updateMetric(st.cpu, st.cpuTempAvailable, st.cpuTempC);
        if (nowCardGpu != null) nowCardGpu.updateMetric(st.gpu, st.gpuTempAvailable, st.gpuTempC);
        if (nowCardRam != null) nowCardRam.updateMetric(st.ram, false, 0);

        if (tvRecTimer != null && activeTab == 3 && activeModeSub == 0) {
            setTextIfChanged(tvRecTimer, st.recording ? ("Recording  " + fmtSec(st.recordingSec)) : "Ready");
            tvRecTimer.setTextColor(st.recording ? Color.rgb(242, 72, 72) : activeAccentColor);
        }
        if (btnGameRecord != null && activeTab == 3 && activeModeSub == 0) {
            btnGameRecord.setContent(Icons.RECORD, st.recording ? ("Stop " + fmtSec(st.recordingSec)) : "Record");
            btnGameRecord.setTokens(
                    st.recording ? Color.argb(120, 212, 66, 66) : neutralFill(),
                    st.recording ? Color.argb(86, 255, 130, 130) : Color.argb(46, 255, 255, 255),
                    st.recording ? Color.rgb(255, 138, 132) : surfaceInk());
        }
        if (tvPresentTimer != null && activeTab == 3 && activeModeSub == 1) {
            long el = presentingActive ? (System.currentTimeMillis() - presentStartMs) / 1000L : 0L;
            setTextIfChanged(tvPresentTimer, String.format(Locale.US, "%02d:%02d", el / 60L, el % 60L));
        }
        if (tvPresentTimer != null && activeTab == 3 && activeModeSub == 1 && presentingActive) {
            int el = (int) ((System.currentTimeMillis() - presentStartMs) / 1000L);
            setTextIfChanged(tvPresentTimer, "Elapsed  " + fmtSec(el));
        }

        // Only rebuild Stream Deck Apps grid when slots, icons, or mute state actually changed
        StringBuilder sig = new StringBuilder();
        sig.append(st.micMuted).append('|').append(st.muted).append('|').append(lightSurface).append('|').append(deckFullscreen);
        for (PinnedDeckClient.AppSlot s : st.apps) {
            sig.append('|').append(s.label).append(':').append(s.configured).append(':').append(s.iconB64.length());
        }
        String appsSig = sig.toString();
        if (!appsSig.equals(lastAppsSignature)) {
            lastAppsSignature = appsSig;
            rebuildAppsGrid();
        }

        // Only rebuild Shelf, Clipboard & To-Do when changed
        StringBuilder scSig = new StringBuilder();
        for (PinnedDeckClient.ShelfItem sf : st.shelf) scSig.append(sf.name).append(':').append(sf.sizeBytes).append('|');
        scSig.append('#');
        for (PinnedDeckClient.ClipItem ci : st.clipboard) scSig.append(ci.text).append(':').append(ci.pinned).append('|');
        scSig.append('#');
        for (PinnedDeckClient.TodoItem ti : st.todos) scSig.append(ti.text).append(':').append(ti.done).append('|');
        String scStr = scSig.toString();
        if (!scStr.equals(lastShelfClipSig)) {
            lastShelfClipSig = scStr;
            rebuildShelfAndClipboard(st);
            rebuildNowWidgets(st);
        }
        refreshPairingSummary();

        if (store.isMediaNotifEnabled() && st.hasMedia) {
            DeckMediaNotificationService.updatePlayback(this, st.mediaTitle, st.mediaArtist, st.isPlaying);
        }
    }

    private void applyDisconnectedState(String reason) {
        setStatusDotStyle(Color.rgb(240, 165, 65),
                store.isPaired() ? "OFFLINE" : "PAIR",
                Color.argb(56, 240, 165, 65), Color.rgb(255, 200, 110));
        tvTopStatus.setText(store.isPaired() ? store.getPcName() : "Pair PC");
        setTextIfChanged(tvBannerNotice, reason == null ? "Waiting for Private Wi-Fi connection..." : reason);
        tvBannerNotice.setTextColor(Color.rgb(240, 185, 85));
        tvBannerNotice.setVisibility(View.VISIBLE);
        refreshPairingSummary();
    }

    private interface RemoteOp {
        void run() throws Exception;
    }

    private void sendAsync(RemoteOp op) {
        if (!store.isPaired()) {
            runOnUiThread(() -> Toast.makeText(this, "Pair with your PC first", Toast.LENGTH_SHORT).show());
            return;
        }
        cmdExecutor.execute(() -> {
            try { op.run(); }
            catch (final Exception ex) {
                boolean is401 = (ex instanceof SecurityException)
                        && ex.getMessage() != null
                        && ex.getMessage().contains("HTTP 401");
                if (is401) {
                    deviceRevoked = true;
                    runOnUiThread(() -> {
                        DeckMediaNotificationService.stopService(MainActivity.this);
                        applyDisconnectedState("Device removed on PC — tap Pair PC to re-pair.");
                    });
                } else {
                    runOnUiThread(() -> applyDisconnectedState(ex.getMessage()));
                }
            }
        });
    }

    private static String fmtSec(int sec) {
        int s = Math.max(0, sec);
        return String.format(Locale.US, "%d:%02d", s / 60, s % 60);
    }

    /**
     * Assigning identical text still triggers a measure/layout pass, and these
     * fields are refreshed once a second, so only write when the value changed.
     */
    private static void setTextIfChanged(TextView tv, String value) {
        if (tv == null || value == null) return;
        CharSequence current = tv.getText();
        if (current != null && current.toString().equals(value)) return;
        tv.setText(value);
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        if (requestCode == REQ_PAIR && resultCode == RESULT_OK) {
            store.reload();
            deviceRevoked = false;
            refreshPairingSummary();
            uiHandler.removeCallbacks(pollRunnable);
            uiHandler.post(pollRunnable);
            Toast.makeText(this, "Connected to " + store.getPcName(), Toast.LENGTH_SHORT).show();
        }
        super.onActivityResult(requestCode, resultCode, data);
    }

    @Override
    protected void onDestroy() {
        uiHandler.removeCallbacks(pollRunnable);
        pollExecutor.shutdownNow();
        cmdExecutor.shutdownNow();
        padUdpExecutor.shutdownNow();
        super.onDestroy();
    }
}
