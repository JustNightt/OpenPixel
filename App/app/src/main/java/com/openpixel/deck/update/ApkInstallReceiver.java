package com.openpixel.deck.update;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageInstaller;
import android.os.Handler;
import android.os.Looper;
import android.widget.Toast;

import com.openpixel.deck.ui.MainActivity;

/**
 * Receives PackageInstaller commit results (required on Android 12-16 instead of
 * PendingIntent.getActivity, which Android 14+ blocks in the background) and
 * relaunches OpenPixel Deck automatically after an in-place update completes.
 */
public final class ApkInstallReceiver extends BroadcastReceiver {

    @Override
    public void onReceive(Context context, Intent intent) {
        if (context == null || intent == null) return;
        String action = intent.getAction();

        if (Intent.ACTION_MY_PACKAGE_REPLACED.equals(action)) {
            // App was just updated in-place: clean cached APKs and relaunch cleanly!
            ApkAutoUpdater.clearCachedUpdates(context);
            try {
                Intent launch = new Intent(context, MainActivity.class);
                launch.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP);
                context.startActivity(launch);
            } catch (Exception ignored) { }
            return;
        }

        if (!ApkAutoUpdater.ACTION_INSTALL_RESULT.equals(action)) return;

        int status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE);
        String message = intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE);

        if (status == PackageInstaller.STATUS_PENDING_USER_ACTION) {
            Intent confirm = intent.getParcelableExtra(Intent.EXTRA_INTENT);
            if (confirm != null) {
                confirm.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                try {
                    context.startActivity(confirm);
                } catch (Exception ex) {
                    showToast(context, "Could not open installer: " + ex.getMessage());
                }
            }
        } else if (status == PackageInstaller.STATUS_SUCCESS) {
            ApkAutoUpdater.clearCachedUpdates(context);
            showToast(context, "OpenPixel Deck updated!");
        } else if (status == PackageInstaller.STATUS_FAILURE_ABORTED) {
            // User cancelled — stay quiet
        } else if (status == PackageInstaller.STATUS_FAILURE_CONFLICT ||
                   status == PackageInstaller.STATUS_FAILURE_INCOMPATIBLE) {
            showToast(context, "Update conflict — uninstall old APK once and reinstall main.apk.");
        } else {
            showToast(context, "Update failed (" + status + "): " + (message != null ? message : "unknown error"));
        }
    }

    private static void showToast(final Context ctx, final String text) {
        new Handler(Looper.getMainLooper()).post(() -> {
            try {
                Toast.makeText(ctx.getApplicationContext(), text, Toast.LENGTH_LONG).show();
            } catch (Exception ignored) { }
        });
    }
}
