package com.openpixel.deck.ui;

import android.content.Context;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.RectF;
import android.os.SystemClock;
import android.view.View;

/**
 * Frosted telemetry stat card matching NotchPixel Deck's PC tab:
 * centered bold percentage (e.g. "45%") above compact label ("CPU" / "GPU · 61°C" / "RAM").
 */
public final class LiquidStatCardView extends View {

    private final String metricTitle;
    private final int accentColor;

    private final Paint cardPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint rimPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint valuePaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint captionPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final RectF cardRect = new RectF();

    private int targetPercent = 0;
    private float displayPercent = 0f;
    private boolean tempAvailable = false;
    private int tempC = 0;
    private boolean lightSurface = false;
    private long lastFrameMs = 0L;

    public LiquidStatCardView(Context ctx, String title, int accentColor) {
        super(ctx);
        this.metricTitle = title;
        this.accentColor = accentColor;
        rimPaint.setStyle(Paint.Style.STROKE);
        rimPaint.setStrokeWidth(ctx.getResources().getDisplayMetrics().density);
        valuePaint.setTypeface(Type.SEMIBOLD);
        valuePaint.setTextAlign(Paint.Align.CENTER);
        valuePaint.setLetterSpacing(-0.025f);
        valuePaint.setFontFeatureSettings("'tnum'");
        captionPaint.setTypeface(Type.REGULAR);
        captionPaint.setTextAlign(Paint.Align.CENTER);
    }

    public void updateMetric(int pct, boolean hasTemp, int tC) {
        int clamped = Math.max(0, Math.min(100, pct));
        boolean changed = clamped != targetPercent || hasTemp != tempAvailable || tC != tempC;
        targetPercent = clamped;
        tempAvailable = hasTemp;
        tempC = tC;
        if (!changed) return;
        if (Motion.reduced()) {
            displayPercent = clamped;
            invalidate();
        } else {
            lastFrameMs = SystemClock.uptimeMillis();
            postInvalidateOnAnimation();
        }
    }

    public void setLightSurface(boolean light) {
        if (lightSurface == light) return;
        lightSurface = light;
        invalidate();
    }

    @Override
    protected void onMeasure(int widthMeasureSpec, int heightMeasureSpec) {
        float dp = getResources().getDisplayMetrics().density;
        int w = MeasureSpec.getSize(widthMeasureSpec);
        int hMode = MeasureSpec.getMode(heightMeasureSpec);
        int h = (hMode == MeasureSpec.EXACTLY)
                ? MeasureSpec.getSize(heightMeasureSpec)
                : Math.round(78 * dp);
        setMeasuredDimension(w, h);
    }

    @Override
    protected void onDraw(Canvas canvas) {
        super.onDraw(canvas);
        float density = getResources().getDisplayMetrics().density;
        int w = getWidth();
        int h = getHeight();
        if (w <= 0 || h <= 0) return;

        float diff = targetPercent - displayPercent;
        boolean easing = Math.abs(diff) > 0.12f && !Motion.reduced();
        if (easing) {
            long now = SystemClock.uptimeMillis();
            float dt = lastFrameMs == 0L ? 0.016f : (now - lastFrameMs) / 1000f;
            lastFrameMs = now;
            displayPercent += diff * (1f - (float) Math.exp(-dt * 9f));
        } else {
            displayPercent = targetPercent;
        }

        float inset = 1f * density;
        float radius = 18f * density;
        cardRect.set(inset, inset, w - inset, h - inset);

        // Translucent frosted glass surface so blurred album art shines through
        cardPaint.setColor(lightSurface
                ? Color.argb(215, 255, 255, 255)
                : Color.argb(38, 255, 255, 255));
        canvas.drawRoundRect(cardRect, radius, radius, cardPaint);

        rimPaint.setColor(lightSurface ? Color.argb(42, 18, 24, 32) : Color.argb(46, 255, 255, 255));
        canvas.drawRoundRect(cardRect, radius, radius, rimPaint);

        float cx = w * 0.5f;
        int rounded = Math.round(displayPercent);
        valuePaint.setTypeface(Type.SEMIBOLD);
        valuePaint.setTextSize(21f * getResources().getDisplayMetrics().scaledDensity);
        valuePaint.setColor(lightSurface ? Color.rgb(16, 18, 24) : Color.rgb(246, 248, 252));
        canvas.drawText(rounded + "%", cx, h * 0.48f, valuePaint);

        captionPaint.setTypeface(Type.REGULAR);
        captionPaint.setTextSize(10.5f * getResources().getDisplayMetrics().scaledDensity);
        captionPaint.setColor(lightSurface ? Color.argb(168, 48, 56, 68) : Color.argb(175, 224, 232, 242));
        String sub = (tempAvailable && tempC > 0)
                ? (metricTitle + " \u00B7 " + tempC + "\u00B0C")
                : metricTitle;
        canvas.drawText(sub, cx, h * 0.74f, captionPaint);

        if (easing) postInvalidateOnAnimation();
    }
}
