package com.openpixel.deck.ui;

import android.content.Context;
import android.graphics.Typeface;
import android.util.TypedValue;
import android.widget.TextView;

/**
 * The deck's type scale using the embedded Geist font family (matching NotchPixel Deck).
 */
public final class Type {

    public static Typeface REGULAR = Typeface.create("sans-serif", Typeface.NORMAL);
    public static Typeface MEDIUM = Typeface.create("sans-serif-medium", Typeface.NORMAL);
    public static Typeface SEMIBOLD = Typeface.create("sans-serif-medium", Typeface.BOLD);
    public static Typeface BOLD = Typeface.create("sans-serif", Typeface.BOLD);

    private static boolean initialized = false;

    private Type() {}

    public static void init(Context ctx) {
        if (initialized || ctx == null) return;
        initialized = true;
        try {
            REGULAR = Typeface.createFromAsset(ctx.getAssets(), "Geist-Regular.ttf");
            MEDIUM = Typeface.createFromAsset(ctx.getAssets(), "Geist-Medium.ttf");
            SEMIBOLD = Typeface.createFromAsset(ctx.getAssets(), "Geist-SemiBold.ttf");
            BOLD = Typeface.createFromAsset(ctx.getAssets(), "Geist-Bold.ttf");
        } catch (Throwable ignored) {
            // Fallback to system sans-serif if assets unavailable in JVM tests
        }
    }

    /** 22sp, tight. Screen titles and the big media line. */
    public static void display(TextView v) {
        style(v, 21f, SEMIBOLD, -0.022f);
    }

    /** 19sp. Section and screen headers. */
    public static void title(TextView v) {
        style(v, 19f, SEMIBOLD, -0.018f);
    }

    /** 15sp. Card headers. */
    public static void headline(TextView v) {
        style(v, 14.5f, MEDIUM, -0.008f);
    }

    /** 13.5sp. Body copy and list rows. */
    public static void body(TextView v) {
        style(v, 13.5f, REGULAR, 0.000f);
    }

    /** 11.5sp. Secondary lines and captions. */
    public static void caption(TextView v) {
        style(v, 11.5f, REGULAR, 0.008f);
    }

    /** 10sp, open tracking. All-caps metadata such as badges. */
    public static void label(TextView v) {
        style(v, 10f, MEDIUM, 0.065f);
    }

    /** Tabular figures so live numbers do not jitter their width. */
    public static void numeric(TextView v, float sp) {
        style(v, sp, SEMIBOLD, -0.020f);
        v.setFontFeatureSettings("'tnum'");
    }

    public static void style(TextView v, float sp, Typeface face, float tracking) {
        v.setTextSize(TypedValue.COMPLEX_UNIT_SP, sp);
        v.setTypeface(face);
        v.setLetterSpacing(tracking);
        v.getPaint().setFakeBoldText(false);
        v.setIncludeFontPadding(false);
    }

    public static float spToPx(TextView v, float sp) {
        return sp * v.getResources().getDisplayMetrics().scaledDensity;
    }
}
