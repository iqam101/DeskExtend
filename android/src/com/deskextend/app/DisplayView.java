package com.deskextend.app;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.RectF;
import android.os.Build;
import android.view.MotionEvent;
import android.view.SurfaceHolder;
import android.view.SurfaceView;

/** Draws the PC screen as large as possible without distorting it, and reports touches in 0..1 coordinates. */
public class DisplayView extends SurfaceView {
    public interface TouchListener { void onTouch(int action, float x, float y); }

    private final Paint paint = new Paint(Paint.FILTER_BITMAP_FLAG);
    private volatile RectF area = new RectF();
    private TouchListener listener;

    public DisplayView(Context context) { super(context); }

    public void setTouchListener(TouchListener listener) { this.listener = listener; }

    /** Called from the drawing thread. */
    void show(Bitmap picture) {
        SurfaceHolder holder = getHolder();
        if (!holder.getSurface().isValid()) return;
        Canvas canvas = Build.VERSION.SDK_INT >= 26 ? holder.lockHardwareCanvas() : holder.lockCanvas();
        if (canvas == null) return;
        try {
            float w = canvas.getWidth(), h = canvas.getHeight();
            float scale = Math.min(w / picture.getWidth(), h / picture.getHeight());
            float dw = picture.getWidth() * scale, dh = picture.getHeight() * scale;
            RectF to = new RectF((w - dw) / 2, (h - dh) / 2, (w + dw) / 2, (h + dh) / 2);
            canvas.drawColor(Color.BLACK);
            canvas.drawBitmap(picture, null, to, paint);
            area = to;
        } finally {
            holder.unlockCanvasAndPost(canvas);
        }
    }

    @Override
    public boolean onTouchEvent(MotionEvent e) {
        RectF a = area;
        if (listener == null || a.isEmpty()) return true;
        int action;
        switch (e.getActionMasked()) {
            case MotionEvent.ACTION_DOWN: action = StreamClient.DOWN; break;
            case MotionEvent.ACTION_MOVE: action = StreamClient.MOVE; break;
            case MotionEvent.ACTION_UP:
            case MotionEvent.ACTION_CANCEL: action = StreamClient.UP; break;
            default: return true;
        }
        listener.onTouch(action, clamp((e.getX() - a.left) / a.width()), clamp((e.getY() - a.top) / a.height()));
        return true;
    }

    private static float clamp(float v) { return Math.max(0f, Math.min(1f, v)); }
}
