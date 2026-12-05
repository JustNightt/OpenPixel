package com.openpixel.deck.service;

import java.util.HashMap;
import java.util.Locale;
import java.util.Map;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * Extracts verification / 2FA / OTP codes and sender info from SMS and all Email app notifications.
 * Zero login required — parses notifications from Gmail (all accounts), Outlook, Yahoo, Proton,
 * Samsung Mail, Google Messages, Samsung Messages, WhatsApp, Telegram, etc.
 */
public final class OtpCodeExtractor {
    public static final class Result {
        public final String code;
        public final String sender;
        public final String source;

        public Result(String code, String sender, String source) {
            this.code = code;
            this.sender = sender;
            this.source = source;
        }
    }

    private static final long DEDUPE_WINDOW_MS = 60_000L;
    private static final Map<String, Long> RECENT_CODES = new HashMap<>();

    private static final Pattern OTP_KEYWORD = Pattern.compile(
            "\\b(verif(?:y|ication)|code|otp|one[-\\s]?time|passcode|security\\s+code|login|log\\s+in|sign[-\\s]?in|2fa|two[-\\s]?factor|confirm(?:ation)?|pin|authenticat(?:e|ion)|access\\s+code|authorization|single[-\\s]?use)\\b",
            Pattern.CASE_INSENSITIVE);

    // G-123456 (Google SMS/email format)
    private static final Pattern GOOGLE_PREFIX_CODE = Pattern.compile("\\bG-(\\d{5,8})\\b");

    // Explicit labeled code: "code is 482910", "OTP: 482-910", "code: 482 910", "PIN is 4910"
    private static final Pattern LABELED_NUMERIC = Pattern.compile(
            "(?:code|otp|passcode|pin|token|password|key)\\s*(?:is|:|=|-|\\s)\\s*([0-9]{4,8}|[0-9]{3}[-\\s][0-9]{3})\\b",
            Pattern.CASE_INSENSITIVE);

    // Reverse labeled: "482910 is your verification code"
    private static final Pattern REVERSE_LABELED = Pattern.compile(
            "\\b([0-9]{4,8}|[0-9]{3}[-\\s][0-9]{3})\\s+is\\s+(?:your|the)\\s+(?:[a-z0-9-]+\\s+){0,3}(?:code|otp|passcode|pin)\\b",
            Pattern.CASE_INSENSITIVE);

    // Explicit labeled alphanumeric OTP (e.g. "code: A9K2M7" — must contain both letter and digit)
    private static final Pattern LABELED_ALPHANUM = Pattern.compile(
            "(?:code|otp|passcode)\\s*(?:is|:|=)\\s*([A-Z0-9]{6,8})\\b",
            Pattern.CASE_INSENSITIVE);

    // Standalone 4-8 digit or 3-3 split numeric code
    private static final Pattern STANDALONE_CODE = Pattern.compile(
            "(?<![\\$\\+\\d.,/#-])(\\d{3}[-\\s]\\d{3}|\\d{4,8})(?![\\d.,%])");

    private static final String[] KNOWN_BRANDS = {
            "Google", "Discord", "GitHub", "Amazon", "Apple", "Microsoft", "Instagram",
            "Facebook", "Meta", "PayPal", "Steam", "Chase", "Bank of America", "Wells Fargo",
            "Citi", "Capital One", "Coinbase", "Stripe", "OpenAI", "ChatGPT", "Claude",
            "Anthropic", "Uber", "Netflix", "Spotify", "TikTok", "Snapchat", "Roblox",
            "Epic Games", "PlayStation", "Xbox", "Nintendo", "Twitch", "Reddit", "LinkedIn",
            "Dropbox", "Cloudflare", "Notion", "Slack", "Zoom", "Shop", "Shopify", "Venmo",
            "Cash App", "Zelle", "Robinhood", "Payoneer", "Wise", "Airbnb", "DoorDash",
            "X", "Twitter", "WhatsApp", "Telegram", "Signal", "Yahoo", "Proton", "iCloud"
    };

    private OtpCodeExtractor() {}

    public static boolean isEmailOrSmsPackage(String pkg) {
        if (pkg == null) return false;
        String p = pkg.toLowerCase(Locale.US);
        return p.contains("mail") || p.contains("gmail") || p.contains("outlook") ||
                p.contains("messaging") || p.contains("mms") || p.contains("sms") ||
                p.contains("gm") && p.equals("com.google.android.gm") ||
                p.contains("proton") || p.contains("spark") || p.contains("fastmail") ||
                p.contains("k9") || p.contains("thunderbird") || p.contains("bluemail") ||
                p.contains("edison") || p.contains("zoho") || p.contains("aquamail") ||
                p.contains("whatsapp") || p.contains("telegram") || p.contains("signal") ||
                p.contains("textra") || p.contains("pulse") || p.contains("chompsms");
    }

    public static String sourceLabelForPackage(String pkg) {
        if (pkg == null || pkg.isEmpty()) return "SMS";
        String p = pkg.toLowerCase(Locale.US);
        if (p.equals("com.google.android.gm")) return "Gmail";
        if (p.contains("outlook")) return "Outlook";
        if (p.contains("yahoo") && p.contains("mail")) return "Yahoo Mail";
        if (p.contains("protonmail") || p.contains("proton.android.mail")) return "Proton Mail";
        if (p.contains("samsung.android.email")) return "Samsung Mail";
        if (p.contains("spark")) return "Spark";
        if (p.contains("fastmail")) return "Fastmail";
        if (p.contains("k9") || p.contains("thunderbird")) return "Email";
        if (p.contains("mail")) return "Email";
        if (p.contains("messaging") || p.contains("mms") || p.contains("sms") || p.contains("textra")) return "SMS";
        if (p.contains("whatsapp")) return "WhatsApp";
        if (p.contains("telegram")) return "Telegram";
        if (p.contains("signal")) return "Signal";
        return "Notification";
    }

    public static Result extract(String pkg, String title, String text, String bigText, String subText) {
        String t = safe(title);
        String body = safe(bigText).length() > safe(text).length() ? safe(bigText) : safe(text);
        String combined = (t + " " + body + " " + safe(subText)).trim();
        if (combined.length() < 4) return null;

        boolean isKnownCommApp = isEmailOrSmsPackage(pkg);
        boolean hasKeyword = OTP_KEYWORD.matcher(combined).find() || GOOGLE_PREFIX_CODE.matcher(combined).find();
        if (!hasKeyword) return null;

        // If it's not an email/SMS/messaging app, require explicit labeled code to avoid random noise
        String code = null;

        Matcher g = GOOGLE_PREFIX_CODE.matcher(combined);
        if (g.find()) {
            code = g.group(1);
        }

        if (code == null) {
            Matcher rev = REVERSE_LABELED.matcher(combined);
            if (rev.find()) code = cleanCode(rev.group(1));
        }

        if (code == null) {
            Matcher lab = LABELED_NUMERIC.matcher(combined);
            if (lab.find()) code = cleanCode(lab.group(1));
        }

        if (code == null) {
            Matcher alpha = LABELED_ALPHANUM.matcher(combined);
            if (alpha.find()) {
                String cand = alpha.group(1).toUpperCase(Locale.US);
                if (hasDigitAndLetter(cand)) code = cand;
            }
        }

        if (code == null && isKnownCommApp) {
            Matcher st = STANDALONE_CODE.matcher(body.isEmpty() ? combined : body);
            while (st.find()) {
                String cand = cleanCode(st.group(1));
                if (isLikelyFalsePositive(cand, combined)) continue;
                code = cand;
                break;
            }
        }

        if (code == null || code.length() < 4 || code.length() > 8) return null;

        String source = sourceLabelForPackage(pkg);
        String sender = resolveSender(t, combined, source);
        return new Result(code, sender, source);
    }

    public static synchronized boolean shouldRelayNow(String code) {
        if (code == null || code.isEmpty()) return false;
        long now = System.currentTimeMillis();
        RECENT_CODES.entrySet().removeIf(e -> (now - e.getValue()) > DEDUPE_WINDOW_MS);
        Long prev = RECENT_CODES.get(code);
        if (prev != null && (now - prev) < DEDUPE_WINDOW_MS) {
            return false;
        }
        RECENT_CODES.put(code, now);
        return true;
    }

    private static String cleanCode(String raw) {
        if (raw == null) return "";
        return raw.replace("-", "").replace(" ", "").trim();
    }

    private static boolean hasDigitAndLetter(String s) {
        boolean d = false, l = false;
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            if (Character.isDigit(c)) d = true;
            else if (Character.isLetter(c)) l = true;
        }
        return d && l;
    }

    private static boolean isLikelyFalsePositive(String digits, String fullText) {
        if (digits.length() == 4) {
            try {
                int v = Integer.parseInt(digits);
                if (v >= 1990 && v <= 2039) return true; // calendar year
            } catch (NumberFormatException ignored) { }
        }
        // Reject if part of a 10-digit phone number
        if (fullText.contains("-" + digits) && digits.length() == 4) return true;
        return false;
    }

    private static String resolveSender(String title, String combined, String source) {
        // 1. Check known brands in title first, then in full body
        String tLow = title.toLowerCase(Locale.US);
        for (String brand : KNOWN_BRANDS) {
            if (brand.length() >= 2 && containsWord(tLow, brand.toLowerCase(Locale.US))) {
                return brand;
            }
        }
        String cLow = combined.toLowerCase(Locale.US);
        for (String brand : KNOWN_BRANDS) {
            if (brand.length() >= 3 && containsWord(cLow, brand.toLowerCase(Locale.US))) {
                return brand;
            }
        }

        // 2. Clean up notification title (e.g., "Notion <no-reply@makenotion.com>" -> "Notion")
        String cleaned = title.trim();
        int lt = cleaned.indexOf('<');
        if (lt > 0) cleaned = cleaned.substring(0, lt).trim();
        cleaned = cleaned.replace("\"", "").trim();
        if (cleaned.contains("@")) {
            int at = cleaned.indexOf('@');
            String domain = cleaned.substring(at + 1);
            int dot = domain.indexOf('.');
            if (dot > 1) {
                String host = domain.substring(0, dot);
                cleaned = Character.toUpperCase(host.charAt(0)) + host.substring(1);
            }
        }
        if (!cleaned.isEmpty() && !cleaned.equalsIgnoreCase(source) && cleaned.length() <= 34) {
            return cleaned;
        }
        return source;
    }

    private static boolean containsWord(String haystack, String needle) {
        int idx = haystack.indexOf(needle);
        while (idx >= 0) {
            boolean leftOk = idx == 0 || !Character.isLetterOrDigit(haystack.charAt(idx - 1));
            int end = idx + needle.length();
            boolean rightOk = end >= haystack.length() || !Character.isLetterOrDigit(haystack.charAt(end));
            if (leftOk && rightOk) return true;
            idx = haystack.indexOf(needle, idx + 1);
        }
        return false;
    }

    private static String safe(String s) {
        return s == null ? "" : s.trim();
    }
}
