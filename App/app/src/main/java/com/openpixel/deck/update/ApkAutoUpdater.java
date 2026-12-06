package com.openpixel.deck.update;

import android.app.Activity;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageInfo;
import android.content.pm.PackageInstaller;
import android.content.pm.PackageManager;
import android.net.Uri;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.provider.Settings;
import android.widget.Toast;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedInputStream;
import java.io.BufferedReader;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.util.List;

/**
 * Direct GitHub Releases in-app auto-updater for Android (zero Google Play Store dependency).
 * Checks https://api.github.com/repos/JustNightt/OpenPixel/releases/latest,
 * automatically downloads the newer main.apk in the background, and installs it in-place
 * via Android's native PackageInstaller.Session + BroadcastReceiver API (Android 12-16 compliant)
 * with USER_ACTION_NOT_REQUIRED so future updates install automatically while preserving paired PC secrets.
 */
public final class ApkAutoUpdater {

    public static final String ACTION_INSTALL_RESULT = "com.openpixel.deck.ACTION_INSTALL_UPDATE";
    private static final String LATEST_RELEASE_API =
            "https://api.github.com/repos/JustNightt/OpenPixel/releases/latest";

    public interface Callback {
        void onDownloading(String versionTag, int percent);
        void onUpdateReady(String versionTag, File apkFile);
        void onError(String message);
    }

    private ApkAutoUpdater() {}

    public static void clearCachedUpdates(Context ctx) {
        try {
            File dir = new File(ctx.getCacheDir(), "updates");
            if (dir.exists() && dir.isDirectory()) {
                File[] files = dir.listFiles();
                if (files != null) {
                    for (File f : files) {
                        try { f.delete(); } catch (Exception ignored) { }
                    }
                }
            }
        } catch (Exception ignored) { }
    }

    public static void checkAndDownloadAsync(final Context ctx, final Callback cb) {
        new Thread(() -> {
            try {
                String currentVer = getInstalledVersionName(ctx);
                String jsonStr = fetchUrlString(LATEST_RELEASE_API);
                if (jsonStr == null || jsonStr.isEmpty()) return;

                JSONObject root = new JSONObject(jsonStr);
                String tag = root.optString("tag_name", "").trim();
                // Only prompt if GitHub's latest release is strictly newer than the installed build
                if (!isNewerVersion(tag, currentVer)) {
                    clearCachedUpdates(ctx);
                    return;
                }

                JSONArray assets = root.optJSONArray("assets");
                if (assets == null) return;

                String apkUrl = "";
                for (int i = 0; i < assets.length(); i++) {
                    JSONObject a = assets.optJSONObject(i);
                    if (a == null) continue;
                    String name = a.optString("name", "").toLowerCase();
                    String url = a.optString("browser_download_url", "");
                    if (name.endsWith(".apk") && !url.isEmpty()) {
                        if (apkUrl.isEmpty() || name.equals("main.apk") || name.contains("deck")) {
                            apkUrl = url;
                        }
                    }
                }
                if (apkUrl.isEmpty()) return;

                File dir = new File(ctx.getCacheDir(), "updates");
                if (!dir.exists()) dir.mkdirs();
                File target = new File(dir, sanitize(tag) + ".apk");
                File part = new File(dir, sanitize(tag) + ".apk.part");

                if (!target.exists() || target.length() < 32 * 1024) {
                    if (!downloadApk(apkUrl, part, tag, cb)) {
                        if (part.exists()) part.delete();
                        return;
                    }
                    // Verify APK ("PK") zip magic header
                    try (FileInputStream fis = new FileInputStream(part)) {
                        int b0 = fis.read();
                        int b1 = fis.read();
                        if (b0 != 'P' || b1 != 'K') {
                            part.delete();
                            return;
                        }
                    }
                    if (target.exists()) target.delete();
                    if (!part.renameTo(target)) return;
                }

                if (cb != null) cb.onUpdateReady(tag, target);
            } catch (Exception ex) {
                if (cb != null) cb.onError(ex.getMessage());
            }
        }, "ApkAutoUpdater").start();
    }

    /**
     * Streams the downloaded APK into Android's native PackageInstaller session on a background thread
     * and commits via explicit BroadcastReceiver PendingIntent (required on Android 12-16).
     * On Android 12+, USER_ACTION_NOT_REQUIRED enables automatic in-place self-updates once
     * 'Install unknown apps' is enabled.
     */
    public static void installApk(final Activity activity, final File apkFile) {
        if (activity == null || apkFile == null || !apkFile.exists()) return;
        final Context appCtx = activity.getApplicationContext();

        if (!activity.getPackageManager().canRequestPackageInstalls()) {
            Toast.makeText(activity,
                    "Enable 'Install unknown apps' for OpenPixel Deck, then tap Update again.",
                    Toast.LENGTH_LONG).show();
            Intent permIntent = new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                    Uri.parse("package:" + activity.getPackageName()));
            activity.startActivity(permIntent);
            return;
        }

        Toast.makeText(activity, "Installing update...", Toast.LENGTH_SHORT).show();

        new Thread(() -> {
            PackageInstaller.Session session = null;
            try {
                PackageInstaller installer = appCtx.getPackageManager().getPackageInstaller();

                // Clean up any stale/unfinished sessions from prior attempts
                try {
                    List<PackageInstaller.SessionInfo> existing = installer.getMySessions();
                    if (existing != null) {
                        for (PackageInstaller.SessionInfo info : existing) {
                            try { installer.abandonSession(info.getSessionId()); } catch (Exception ignored) { }
                        }
                    }
                } catch (Exception ignored) { }

                PackageInstaller.SessionParams params =
                        new PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL);
                params.setAppPackageName(appCtx.getPackageName());
                params.setSize(apkFile.length());
                params.setInstallReason(PackageManager.INSTALL_REASON_USER);
                if (Build.VERSION.SDK_INT >= 31) {
                    params.setRequireUserAction(PackageInstaller.SessionParams.USER_ACTION_NOT_REQUIRED);
                }

                int sessionId = installer.createSession(params);
                session = installer.openSession(sessionId);

                try (InputStream in = new FileInputStream(apkFile);
                     OutputStream out = session.openWrite("openpixel_update.apk", 0, apkFile.length())) {
                    byte[] buf = new byte[65536];
                    int n;
                    while ((n = in.read(buf)) > 0) {
                        out.write(buf, 0, n);
                    }
                    session.fsync(out);
                }

                Intent callbackIntent = new Intent(appCtx, ApkInstallReceiver.class);
                callbackIntent.setAction(ACTION_INSTALL_RESULT);
                int flags = PendingIntent.FLAG_UPDATE_CURRENT;
                if (Build.VERSION.SDK_INT >= 31) flags |= PendingIntent.FLAG_MUTABLE;
                PendingIntent pi = PendingIntent.getBroadcast(appCtx, sessionId, callbackIntent, flags);
                session.commit(pi.getIntentSender());
                session.close();
                session = null;
            } catch (Exception ex) {
                if (session != null) {
                    try { session.abandon(); } catch (Exception ignored) { }
                    try { session.close(); } catch (Exception ignored) { }
                }
                final String msg = ex.getMessage();
                new Handler(Looper.getMainLooper()).post(() ->
                        Toast.makeText(appCtx, "Update failed: " + msg, Toast.LENGTH_LONG).show());
            }
        }, "ApkInstaller").start();
    }

    /**
     * Kept for backward compatibility with MainActivity.onNewIntent().
     */
    public static boolean handleInstallIntent(Activity activity, Intent intent) {
        if (intent == null || !ACTION_INSTALL_RESULT.equals(intent.getAction())) return false;
        new ApkInstallReceiver().onReceive(activity, intent);
        return true;
    }

    public static String getInstalledVersionName(Context ctx) {
        try {
            PackageInfo pi = ctx.getPackageManager().getPackageInfo(ctx.getPackageName(), 0);
            return pi.versionName != null ? pi.versionName : "0.0.0";
        } catch (Exception ignored) {
            return "0.0.0";
        }
    }

    public static boolean isNewerVersion(String remoteTag, String localVersion) {
        if (remoteTag == null || remoteTag.isEmpty()) return false;
        String r = stripPrefix(remoteTag);
        String l = stripPrefix(localVersion);
        String[] rp = r.split("\\.");
        String[] lp = l.split("\\.");
        int len = Math.max(rp.length, lp.length);
        for (int i = 0; i < len; i++) {
            int rv = i < rp.length ? parseIntSafe(rp[i]) : 0;
            int lv = i < lp.length ? parseIntSafe(lp[i]) : 0;
            if (rv != lv) return rv > lv;
        }
        return false;
    }

    private static String stripPrefix(String v) {
        if (v == null) return "0.0.0";
        String s = v.trim();
        if (s.startsWith("v") || s.startsWith("V")) s = s.substring(1);
        int dash = s.indexOf('-');
        if (dash > 0) s = s.substring(0, dash);
        return s;
    }

    private static int parseIntSafe(String s) {
        try { return Integer.parseInt(s.replaceAll("[^0-9]", "")); } catch (Exception e) { return 0; }
    }

    private static String sanitize(String s) {
        return s.replaceAll("[^A-Za-z0-9._-]", "_");
    }

    private static String fetchUrlString(String urlStr) throws Exception {
        HttpURLConnection conn = (HttpURLConnection) new URL(urlStr).openConnection();
        conn.setConnectTimeout(10000);
        conn.setReadTimeout(12000);
        conn.setRequestProperty("User-Agent", "OpenPixelDeck-Android");
        conn.setRequestProperty("Accept", "application/vnd.github+json");
        if (conn.getResponseCode() != 200) return null;
        StringBuilder sb = new StringBuilder();
        try (BufferedReader br = new BufferedReader(new InputStreamReader(conn.getInputStream()))) {
            String line;
            while ((line = br.readLine()) != null) sb.append(line);
        } finally {
            conn.disconnect();
        }
        return sb.toString();
    }

    private static boolean downloadApk(String urlStr, File outFile, String tag, Callback cb) throws Exception {
        String currentUrl = urlStr;
        HttpURLConnection conn = null;
        for (int hop = 0; hop < 6; hop++) {
            conn = (HttpURLConnection) new URL(currentUrl).openConnection();
            conn.setInstanceFollowRedirects(false);
            conn.setConnectTimeout(15000);
            conn.setReadTimeout(30000);
            conn.setRequestProperty("User-Agent", "OpenPixelDeck-Android");
            int code = conn.getResponseCode();
            if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308) {
                String loc = conn.getHeaderField("Location");
                conn.disconnect();
                conn = null;
                if (loc == null || loc.isEmpty()) return false;
                currentUrl = loc;
                continue;
            }
            if (code != 200) {
                conn.disconnect();
                return false;
            }
            break;
        }
        if (conn == null) return false;

        long total = conn.getContentLengthLong();
        long read = 0;
        int lastPct = -1;
        try (InputStream in = new BufferedInputStream(conn.getInputStream());
             FileOutputStream out = new FileOutputStream(outFile)) {
            byte[] buf = new byte[32768];
            int n;
            while ((n = in.read(buf)) > 0) {
                out.write(buf, 0, n);
                read += n;
                if (total > 0 && cb != null) {
                    int pct = (int) Math.min(100, (read * 100L) / total);
                    if (pct != lastPct && (pct % 5 == 0 || pct == 100)) {
                        lastPct = pct;
                        cb.onDownloading(tag, pct);
                    }
                }
            }
        } finally {
            conn.disconnect();
        }
        return outFile.exists() && outFile.length() > 32 * 1024;
    }
}
