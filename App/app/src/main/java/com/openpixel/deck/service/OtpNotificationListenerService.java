package com.openpixel.deck.service;

import android.app.Notification;
import android.content.ComponentName;
import android.content.Context;
import android.os.Bundle;
import android.provider.Settings;
import android.service.notification.NotificationListenerService;
import android.service.notification.StatusBarNotification;

import com.openpixel.deck.security.PinnedDeckClient;
import com.openpixel.deck.security.SecurePairingStore;

import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * Automatically watches notifications from ALL email apps (every account in Gmail, Outlook,
 * Yahoo, Proton, Samsung Mail, etc.) and ALL SMS/messaging apps — with zero login required —
 * and relays detected verification codes straight to the paired Windows PC Notch.
 */
public final class OtpNotificationListenerService extends NotificationListenerService {
    private static final ExecutorService RELAY_EXEC = Executors.newSingleThreadExecutor();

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
    public void onNotificationPosted(StatusBarNotification sbn) {
        if (sbn == null) return;
        String pkg = sbn.getPackageName();
        if (pkg == null || pkg.equals(getPackageName())) return;

        Notification n = sbn.getNotification();
        if (n == null || n.extras == null) return;
        if ((n.flags & Notification.FLAG_ONGOING_EVENT) != 0) return;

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

        OtpCodeExtractor.Result found = OtpCodeExtractor.extract(pkg, title, text, bigText, subText);
        if (found == null) return;
        if (!OtpCodeExtractor.shouldRelayNow(found.code)) return;

        relayToPc(getApplicationContext(), found);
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

    private static String charSeqToString(CharSequence cs) {
        return cs == null ? "" : cs.toString().trim();
    }
}
