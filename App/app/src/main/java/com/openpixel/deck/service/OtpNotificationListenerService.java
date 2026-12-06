package com.openpixel.deck.service;

import android.app.Notification;
import android.content.ComponentName;
import android.content.Context;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageManager;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.drawable.BitmapDrawable;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.Icon;
import android.os.Bundle;
import android.provider.Settings;
import android.service.notification.NotificationListenerService;
import android.service.notification.StatusBarNotification;

import com.openpixel.deck.security.PinnedDeckClient;
import com.openpixel.deck.security.SecurePairingStore;

import java.io.ByteArrayOutputStream;
import java.util.Arrays;
import java.util.Comparator;
import java.util.HashSet;
import java.util.Set;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * Watches Android notifications to:
 * 1. Always detect & relay 2FA verification codes straight to the PC notch (including existing
 *    unread codes already sitting in the phone's notification shade when connecting).
 * 2. Mirror ALL regular phone notifications (both live and already-present unread ones)
 *    straight to the paired Windows PC notch when enabled.
 */
public final class OtpNotificationListenerService extends NotificationListenerService {
    private static final ExecutorService RELAY_EXEC = Executors.newSingleThreadExecutor();
    private static volatile OtpNotificationListenerService activeInstance;
    private static volatile String lastMirrorKey = "";
    private static volatile long lastMirrorMs = 0L;
    private static final Set<String> syncedExistingKeys = new HashSet<>();

    public static boolean isEnabled(Context ctx) {
        try {
            String flat = Settings.Secure.getString(ctx.getContentResolver(), "enabled_notification_listeners");
            if (flat == null || flat.isEmpty()) return false;
            ComponentName cn = new ComponentName(ctx, OtpNotificationListenerService.class);
            String full = cn.flattenToString();
            String shortName = cn.flattenToShortString();
            return flat.contains(full) || flat.contains(shortName);
        } catch (Exception ignored) {
            return false;
        }
    }

    @Override
    public void onListenerConnected() {
        super.onListenerConnected();
        activeInstance = this;
        syncExistingNotifications(getApplicationContext(), false);
    }

    @Override
    public void onListenerDisconnected() {
        if (activeInstance == this) activeInstance = null;
        super.onListenerDisconnected();
    }

    @Override
    public void onDestroy() {
        if (activeInstance == this) activeInstance = null;
        super.onDestroy();
    }

    /**
     * Syncs all currently active (unread) notifications and OTP codes already sitting in the
     * phone's notification shade straight to the Windows PC notch.
     */
    public static void syncExistingNotifications(final Context ctx, final boolean forceResync) {
        final OtpNotificationListenerService svc = activeInstance;
        if (svc == null || ctx == null) return;
        RELAY_EXEC.execute(() -> {
            try {
                SecurePairingStore store = new SecurePairingStore(ctx);
                if (!store.isPaired()) return;
                StatusBarNotification[] active = svc.getActiveNotifications();
                if (active == null || active.length == 0) return;

                // Sort oldest -> newest so the newest notification ends up at the top of the PC notch
                Arrays.sort(active, Comparator.comparingLong(StatusBarNotification::getPostTime));
                int startIdx = Math.max(0, active.length - 12);
                if (forceResync) {
                    synchronized (syncedExistingKeys) { syncedExistingKeys.clear(); }
                }

                for (int i = startIdx; i < active.length; i++) {
                    StatusBarNotification sbn = active[i];
                    if (sbn == null) continue;
                    String key = sbn.getKey() + "|" + sbn.getPostTime();
                    synchronized (syncedExistingKeys) {
                        if (!forceResync && syncedExistingKeys.contains(key)) continue;
                        syncedExistingKeys.add(key);
                    }
                    svc.processNotification(sbn, true);
                }
            } catch (Exception ignored) { }
        });
    }

    @Override
    public void onNotificationPosted(StatusBarNotification sbn) {
        if (sbn == null) return;
        String key = sbn.getKey() + "|" + sbn.getPostTime();
        synchronized (syncedExistingKeys) {
            if (syncedExistingKeys.size() > 256) syncedExistingKeys.clear();
            syncedExistingKeys.add(key);
        }
        processNotification(sbn, false);
    }

    private void processNotification(StatusBarNotification sbn, boolean isBackfill) {
        if (sbn == null) return;
        String pkg = sbn.getPackageName();
        if (pkg == null || pkg.equals(getPackageName())) return;

        Notification n = sbn.getNotification();
        if (n == null || n.extras == null) return;
        if ((n.flags & Notification.FLAG_ONGOING_EVENT) != 0) return;
        if ((n.flags & Notification.FLAG_GROUP_SUMMARY) != 0) return;

        Bundle ex = n.extras;
        String title = charSeqToString(ex.getCharSequence(Notification.EXTRA_TITLE));
        String text = charSeqToString(ex.getCharSequence(Notification.EXTRA_TEXT));
        String bigText = charSeqToString(ex.getCharSequence(Notification.EXTRA_BIG_TEXT));
        String subText = charSeqToString(ex.getCharSequence(Notification.EXTRA_SUB_TEXT));

        // Gmail & other email apps often place the latest email lines in EXTRA_TEXT_LINES
        CharSequence[] lines = ex.getCharSequenceArray(Notification.EXTRA_TEXT_LINES);
        if (lines != null && lines.length > 0) {
            StringBuilder sb = new StringBuilder(bigText);
            for (int i = lines.length - 1; i >= 0; i--) {
                String l = charSeqToString(lines[i]);
                if (!l.isEmpty()) {
                    if (sb.length() > 0) sb.append('\n');
                    sb.append(l);
                }
            }
            bigText = sb.toString();
        }

        // 1. Verification codes ALWAYS relay to the PC notch, even if general phone notifications are disabled!
        OtpCodeExtractor.Result found = OtpCodeExtractor.extract(pkg, title, text, bigText, subText);
        if (found != null) {
            if (isBackfill || OtpCodeExtractor.shouldRelayNow(found.code)) {
                relayToPc(getApplicationContext(), found);
            }
            return;
        }

        // 2. General phone notification mirroring (skip noisy system UI / Android system entries)
        if ("android".equals(pkg) || "com.android.systemui".equals(pkg)) return;
        String body = !text.isEmpty() ? text : bigText;
        if (title.isEmpty() && body.isEmpty()) return;
        if (body.length() > 140) body = body.substring(0, 139) + "\u2026";
        String appName = resolveAppName(pkg);

        if (!isBackfill) {
            String dedupKey = pkg + "|" + title + "|" + body;
            long now = System.currentTimeMillis();
            if (dedupKey.equals(lastMirrorKey) && (now - lastMirrorMs) < 10_000L) return;
            lastMirrorKey = dedupKey;
            lastMirrorMs = now;
        }

        byte[] previewBytes = extractNotificationImageBytes(n, ex);
        relayNotificationToPc(getApplicationContext(), appName, title, body, previewBytes);
    }

    private byte[] extractNotificationImageBytes(Notification n, Bundle ex) {
        try {
            Bitmap bmp = null;
            Object picObj = ex.get(Notification.EXTRA_PICTURE);
            if (picObj instanceof Bitmap) {
                bmp = (Bitmap) picObj;
            } else if (picObj instanceof Icon) {
                bmp = iconToBitmap((Icon) picObj);
            }
            if (bmp == null) {
                Object bigIcon = ex.get(Notification.EXTRA_LARGE_ICON_BIG);
                if (bigIcon instanceof Bitmap) bmp = (Bitmap) bigIcon;
                else if (bigIcon instanceof Icon) bmp = iconToBitmap((Icon) bigIcon);
            }
            if (bmp == null && n.getLargeIcon() != null) {
                bmp = iconToBitmap(n.getLargeIcon());
            }
            if (bmp == null || bmp.getWidth() < 8 || bmp.getHeight() < 8) return null;

            int maxDim = 64;
            int w = bmp.getWidth();
            int h = bmp.getHeight();
            float scale = Math.min(1.0f, (float) maxDim / Math.max(w, h));
            int tw = Math.max(16, Math.round(w * scale));
            int th = Math.max(16, Math.round(h * scale));
            Bitmap scaled = (tw != w || th != h) ? Bitmap.createScaledBitmap(bmp, tw, th, true) : bmp;
            ByteArrayOutputStream baos = new ByteArrayOutputStream();
            scaled.compress(Bitmap.CompressFormat.JPEG, 70, baos);
            if (scaled != bmp) scaled.recycle();
            byte[] data = baos.toByteArray();
            return (data.length > 32 && data.length <= 256 * 1024) ? data : null;
        } catch (Exception ignored) {
            return null;
        }
    }

    private Bitmap iconToBitmap(Icon icon) {
        try {
            Drawable d = icon.loadDrawable(this);
            if (d == null) return null;
            if (d instanceof BitmapDrawable) {
                return ((BitmapDrawable) d).getBitmap();
            }
            int w = Math.max(24, Math.min(96, d.getIntrinsicWidth()));
            int h = Math.max(24, Math.min(96, d.getIntrinsicHeight()));
            Bitmap b = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888);
            Canvas c = new Canvas(b);
            d.setBounds(0, 0, w, h);
            d.draw(c);
            return b;
        } catch (Exception ignored) {
            return null;
        }
    }

    private String resolveAppName(String pkg) {
        try {
            PackageManager pm = getPackageManager();
            ApplicationInfo ai = pm.getApplicationInfo(pkg, 0);
            CharSequence lbl = pm.getApplicationLabel(ai);
            if (lbl != null && lbl.length() > 0) return lbl.toString();
        } catch (Exception ignored) { }
        return "Phone";
    }

    public static void relayToPc(Context appCtx, OtpCodeExtractor.Result result) {
        if (appCtx == null || result == null) return;
        RELAY_EXEC.execute(() -> {
            try {
                SecurePairingStore store = new SecurePairingStore(appCtx);
                if (!store.isPaired()) return;
                PinnedDeckClient client = new PinnedDeckClient(appCtx, store);
                client.sendOtpCode(result.code, result.sender, result.source);
            } catch (Exception ignored) { }
        });
    }

    public static void relayNotificationToPc(Context appCtx, String appName, String title, String body, byte[] imageBytes) {
        if (appCtx == null) return;
        RELAY_EXEC.execute(() -> {
            try {
                SecurePairingStore store = new SecurePairingStore(appCtx);
                if (!store.isPaired() || !store.isPhoneNotifMirrorEnabled()) return;
                PinnedDeckClient client = new PinnedDeckClient(appCtx, store);
                client.sendPhoneNotification(appName, title, body, imageBytes);
            } catch (Exception ignored) { }
        });
    }

    private static String charSeqToString(CharSequence cs) {
        return cs == null ? "" : cs.toString().trim();
    }
}
