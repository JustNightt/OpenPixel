package com.openpixel.deck.service;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.provider.Telephony;
import android.telephony.SmsMessage;

/**
 * Direct SMS verification code receiver (backup when SMS notifications are muted/hidden).
 * Deduplicated with OtpNotificationListenerService so each code is only sent once.
 */
public final class SmsOtpReceiver extends BroadcastReceiver {
    @Override
    public void onReceive(Context context, Intent intent) {
        if (context == null || intent == null) return;
        if (!Telephony.Sms.Intents.SMS_RECEIVED_ACTION.equals(intent.getAction())) return;
        try {
            SmsMessage[] msgs = Telephony.Sms.Intents.getMessagesFromIntent(intent);
            if (msgs == null || msgs.length == 0) return;

            String sender = "";
            StringBuilder body = new StringBuilder();
            for (SmsMessage m : msgs) {
                if (m == null) continue;
                if (sender.isEmpty() && m.getDisplayOriginatingAddress() != null) {
                    sender = m.getDisplayOriginatingAddress();
                }
                if (m.getMessageBody() != null) {
                    body.append(m.getMessageBody());
                }
            }

            OtpCodeExtractor.Result found = OtpCodeExtractor.extract(
                    "com.google.android.apps.messaging", sender, body.toString(), body.toString(), "SMS");
            if (found == null) return;
            if (!OtpCodeExtractor.shouldRelayNow(found.code)) return;

            OtpNotificationListenerService.relayToPc(context.getApplicationContext(), found);
        } catch (Exception ignored) { }
    }
}
