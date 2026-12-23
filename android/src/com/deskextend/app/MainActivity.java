package com.deskextend.app;

import android.app.Activity;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Color;
import android.graphics.Typeface;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioTrack;
import android.os.Build;
import android.os.Bundle;
import android.util.Log;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowManager;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.TextView;

import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.TimeUnit;

public class MainActivity extends Activity {
    private static final String TAG = "DeskExtend";
    private static final int PORT = 59150, RATE = 48000;

    private DisplayView display;
    private View waiting;
    private Session session;

    @Override
    protected void onCreate(Bundle state) {
        super.onCreate(state);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON | WindowManager.LayoutParams.FLAG_FULLSCREEN);
        if (Build.VERSION.SDK_INT >= 28) {
            WindowManager.LayoutParams p = getWindow().getAttributes();
            p.layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES;
            getWindow().setAttributes(p);
        }

        FrameLayout root = new FrameLayout(this);
        root.setBackgroundColor(Color.BLACK);
        display = new DisplayView(this);
        display.setTouchListener((action, x, y) -> { Session s = session; if (s != null) s.client.send(action, x, y); });
        root.addView(display, fill());
        waiting = waitingScreen();
        root.addView(waiting, fill());
        setContentView(root);
        hideBars();
    }

    private static FrameLayout.LayoutParams fill() {
        return new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT);
    }

    private View waitingScreen() {
        LinearLayout box = new LinearLayout(this);
        box.setOrientation(LinearLayout.VERTICAL);
        box.setGravity(Gravity.CENTER);
        box.setBackgroundColor(Color.parseColor("#101214"));
        int pad = (int) (32 * getResources().getDisplayMetrics().density);
        box.setPadding(pad, pad, pad, pad);
        box.addView(text("Waiting for your PC", 26, "#ECEDEE", Typeface.create("sans-serif-medium", Typeface.NORMAL)));
        TextView help = text("Plug in the USB cable and open DeskExtend on your PC.", 16, "#9298A1", Typeface.DEFAULT);
        help.setPadding(0, pad / 4, 0, 0);
        box.addView(help);
        return box;
    }

    private TextView text(String value, int size, String color, Typeface face) {
        TextView t = new TextView(this);
        t.setText(value);
        t.setTextSize(size);
        t.setTextColor(Color.parseColor(color));
        t.setTypeface(face);
        t.setGravity(Gravity.CENTER);
        return t;
    }

    @SuppressWarnings("deprecation")
    private void hideBars() {
        getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
                | View.SYSTEM_UI_FLAG_LAYOUT_STABLE | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION
                | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION | View.SYSTEM_UI_FLAG_FULLSCREEN);
    }

    @Override
    public void onWindowFocusChanged(boolean focus) {
        super.onWindowFocusChanged(focus);
        if (focus) hideBars();
    }

    @Override
    protected void onResume() {
        super.onResume();
        waiting.setVisibility(View.VISIBLE);
        session = new Session();
        session.start();
    }

    @Override
    protected void onPause() {
        session.stop();
        session = null;
        super.onPause();
    }

    /** Everything that runs while the app is on screen. A fresh one starts on every resume. */
    private final class Session implements StreamClient.Listener {
        final StreamClient client = new StreamClient(PORT, this);
        private final Object frameLock = new Object();
        private final ArrayBlockingQueue<byte[]> sound = new ArrayBlockingQueue<>(16);
        private volatile boolean running = true;
        private byte[] nextFrame;

        void start() {
            Thread draw = new Thread(this::drawLoop, "DeskExtend-Draw");
            draw.setPriority(Thread.MAX_PRIORITY);
            draw.start();
            new Thread(this::soundLoop, "DeskExtend-Sound").start();
            client.start();
        }

        void stop() {
            running = false;
            client.stop();
            synchronized (frameLock) { frameLock.notifyAll(); }
        }

        @Override
        public void onConnected(boolean connected) {
            runOnUiThread(() -> { if (session == this) waiting.setVisibility(connected ? View.GONE : View.VISIBLE); });
        }

        @Override
        public void onFrame(byte[] jpeg, int width, int height) {
            synchronized (frameLock) {
                if (nextFrame != null) client.send(StreamClient.SHOWN, 0, 0); // replaced before it was drawn
                nextFrame = jpeg;
                frameLock.notify();
            }
        }

        @Override
        public void onSound(byte[] pcm) {
            while (!sound.offer(pcm)) sound.poll(); // keep the newest, so sound never lags behind
        }

        private void drawLoop() {
            BitmapFactory.Options options = new BitmapFactory.Options();
            options.inMutable = true;
            Bitmap reuse = null;
            while (running) {
                byte[] jpeg;
                synchronized (frameLock) {
                    while (nextFrame == null && running) {
                        try { frameLock.wait(); } catch (InterruptedException e) { return; }
                    }
                    if (!running) return;
                    jpeg = nextFrame;
                    nextFrame = null;
                }
                try {
                    options.inBitmap = reuse;
                    Bitmap picture;
                    try {
                        picture = BitmapFactory.decodeByteArray(jpeg, 0, jpeg.length, options);
                    } catch (IllegalArgumentException e) { // the size changed
                        options.inBitmap = null;
                        picture = BitmapFactory.decodeByteArray(jpeg, 0, jpeg.length, options);
                    }
                    if (picture != null) { reuse = picture; display.show(picture); }
                } catch (RuntimeException e) {
                    Log.w(TAG, "Skipped a picture", e);
                    reuse = null;
                }
                client.send(StreamClient.SHOWN, 0, 0);
            }
        }

        @SuppressWarnings("deprecation")
        private void soundLoop() {
            AudioTrack track = null;
            try {
                int min = AudioTrack.getMinBufferSize(RATE, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT);
                track = new AudioTrack(AudioManager.STREAM_MUSIC, RATE, AudioFormat.CHANNEL_OUT_STEREO,
                        AudioFormat.ENCODING_PCM_16BIT, Math.max(min, RATE * 4 / 12), AudioTrack.MODE_STREAM);
                track.play();
                while (running) {
                    byte[] pcm = sound.poll(200, TimeUnit.MILLISECONDS);
                    if (pcm != null) track.write(pcm, 0, pcm.length);
                }
            } catch (RuntimeException | InterruptedException e) {
                Log.w(TAG, "No sound", e);
            } finally {
                if (track != null) track.release();
            }
        }
    }
}
