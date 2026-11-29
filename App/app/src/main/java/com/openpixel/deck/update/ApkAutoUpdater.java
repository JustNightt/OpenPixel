package com.openpixel.deck.update;

import android.app.Activity;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageInfo;
import android.content.pm.PackageInstaller;
import android.net.Uri;
import android.os.Build;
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

/**
 * Direct GitHub Releases in-app auto-updater for Android (zero Google Play Store dependency).
 * Checks https://api.github.com/repos/JustNightt/NotchPixel-New/releases/latest,
 * automatically downloads the newer main.apk in the background, and installs it in-place
 * via Android's native PackageInstaller.Session API while preserving all paired PC secrets.
 */
public final class ApkAutoUpdater {

    public static final String ACTION_INSTALL_RESULT = "com.openpixel.deck.ACTION_INSTALL_UPDATE";
    private static final String LATEST_RELEASE_API =
            "https://api.github.com/repos/JustNightt/NotchPixel-New/releases/latest";

    public interface Callback {
        void onDownloading(String versionTag, int percent);
        void onUpdateReady(String versionTag, File apkFile);
        void onError(String message);
    }

    private ApkAutoUpdater() {}

    public static void checkAndDownloadAsync(final Context ctx, final Callback cb) {
        new Thread(() -> {
            try {
                String currentVer = getInstalledVersionName(ctx);
                String jsonStr = fetchUrlString(LATEST_RELEASE_API);
                if (jsonStr == null || jsonStr.isEmpty()) return;

                JSONObject root = new JSONObject(jsonStr);
                String tag = root.optString("tag_name", "").trim();
                if (!isNewerVersion(tag, currentVer)) return;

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
     * Streams the downloaded APK into Android's native PackageInstaller session
     * and launches the 1-tap system Update prompt (preserving paired PC Keystore data).
     */
    public static void installApk(Activity activity, File apkFile) {
        if (activity == null || apkFile == null || !apkFile.exists()) return;
        try {
            if (!activity.getPackageManager().canRequestPackageInstalls()) {
                Toast.makeText(activity,
                        "Enable 'Install unknown apps' for NotchPixel Deck, then tap Update again.",
                        Toast.LENGTH_LONG).show();
                Intent permIntent = new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                        Uri.parse("package:" + activity.getPackageName()));
                activity.startActivity(permIntent);
                return;
            }

            PackageInstaller installer = activity.getPackageManager().getPackageInstaller();
            PackageInstaller.SessionParams params =
                    new PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL);
            params.setSize(apkFile.length());
            int sessionId = installer.createSession(params);
            PackageInstaller.Session session = installer.openSession(sessionId);

            try (InputStream in = new FileInputStream(apkFile);
                 OutputStream out = session.openWrite("openpixel_update", 0, apkFile.length())) {
                byte[] buf = new byte[65536];
                int n;
                while ((n = in.read(buf)) > 0) {
                    out.write(buf, 0, n);
                }
                session.fsync(out);
            }

            Intent callbackIntent = new Intent(activity, activity.getClass());
            callbackIntent.setAction(ACTION_INSTALL_RESULT);
            int flags = PendingIntent.FLAG_UPDATE_CURRENT;
            if (Build.VERSION.SDK_INT >= 31) flags |= PendingIntent.FLAG_MUTABLE;
            PendingIntent pi = PendingIntent.getActivity(activity, sessionId, callbackIntent, flags);
            session.commit(pi.getIntentSender());
            session.close();
        } catch (Exception ex) {
            Toast.makeText(activity, "Update failed: " + ex.getMessage(), Toast.LENGTH_LONG).show();
        }
    }

    /**
     * Handles PackageInstaller callbacks delivered to MainActivity.onNewIntent().
     */
    public static boolean handleInstallIntent(Activity activity, Intent intent) {
        if (intent == null || !ACTION_INSTALL_RESULT.equals(intent.getAction())) return false;
        int status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE);
        if (status == PackageInstaller.STATUS_PENDING_USER_ACTION) {
            Intent confirm = intent.getParcelableExtra(Intent.EXTRA_INTENT);
            if (confirm != null) {
                activity.startActivity(confirm);
            }
        } else if (status == PackageInstaller.STATUS_SUCCESS) {
            Toast.makeText(activity, "NotchPixel Deck updated!", Toast.LENGTH_SHORT).show();
        } else if (status != PackageInstaller.STATUS_FAILURE_ABORTED) {
            String msg = intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE);
            Toast.makeText(activity, "Update error: " + (msg != null ? msg : status), Toast.LENGTH_LONG).show();
        }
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
        conn.setRequestProperty("User-Agent", "NotchPixelDeck-Android");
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
        HttpURLConnection conn = (HttpURLConnection) new URL(urlStr).openConnection();
        conn.setInstanceFollowRedirects(true);
        conn.setConnectTimeout(15000);
        conn.setReadTimeout(30000);
        conn.setRequestProperty("User-Agent", "NotchPixelDeck-Android");
        if (conn.getResponseCode() != 200) {
            conn.disconnect();
            return false;
        }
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
