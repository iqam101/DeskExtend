package com.deskextend.app;

import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.util.concurrent.LinkedBlockingDeque;

/**
 * Connects to the PC through the USB tunnel, reconnects forever, and receives pictures and sound.
 * Contains no Android classes, so it can be tested on a computer.
 */
final class StreamClient {
    interface Listener {
        void onConnected(boolean connected);
        void onFrame(byte[] jpeg, int width, int height);
        void onSound(byte[] pcm);
    }

    static final int MOVE = 1, DOWN = 2, UP = 3, SHOWN = 9;
    private static final int SCRN = 0x5343524E, AUDI = 0x41554449;

    private static final class Message {
        final int action; final float x, y;
        Message(int action, float x, float y) { this.action = action; this.x = x; this.y = y; }
    }

    private final int port;
    private final Listener listener;
    private volatile boolean running = true;
    private volatile Socket socket;
    private volatile LinkedBlockingDeque<Message> outbox;

    StreamClient(int port, Listener listener) { this.port = port; this.listener = listener; }

    void start() {
        Thread t = new Thread(this::run, "DeskExtend-Network");
        t.setPriority(Thread.MAX_PRIORITY);
        t.start();
    }

    void stop() {
        running = false;
        close(socket);
    }

    /** Safe to call from any thread: a separate thread does the sending. */
    void send(int action, float x, float y) {
        LinkedBlockingDeque<Message> box = outbox;
        if (box == null) return;
        if (action == MOVE && box.size() > 4) return; // the newest position will follow
        box.add(new Message(action, x, y));
    }

    private void run() {
        while (running) {
            Socket s = new Socket();
            boolean connected = false;
            try {
                socket = s;
                if (!running) return;
                s.setTcpNoDelay(true);
                s.setReceiveBufferSize(256 * 1024);
                s.connect(new InetSocketAddress("127.0.0.1", port), 2000);
                s.setSoTimeout(7000); // the PC sends something at least every 2 seconds
                DataInputStream in = new DataInputStream(new BufferedInputStream(s.getInputStream(), 64 * 1024));
                startSender(s);
                while (running) {
                    int magic = in.readInt(), length = in.readInt();
                    if (!connected) { connected = true; listener.onConnected(true); }
                    if (magic == SCRN) {
                        int w = in.readInt(), h = in.readInt();
                        if (length <= 0 || length > 20 * 1024 * 1024) throw new IOException("bad picture size");
                        byte[] jpeg = new byte[length];
                        in.readFully(jpeg);
                        listener.onFrame(jpeg, w, h);
                    } else if (magic == AUDI) {
                        if (length < 0 || length > 1024 * 1024) throw new IOException("bad sound size");
                        byte[] pcm = new byte[length];
                        in.readFully(pcm);
                        if (length > 0) listener.onSound(pcm);
                    } else throw new IOException("unknown packet");
                }
            } catch (IOException e) {
                // cable out, or DeskExtend is not open on the PC yet: try again below
            } finally {
                outbox = null;
                close(s);
                if (connected) listener.onConnected(false);
            }
            if (running) try { Thread.sleep(500); } catch (InterruptedException e) { return; }
        }
    }

    private void startSender(final Socket s) {
        final LinkedBlockingDeque<Message> box = new LinkedBlockingDeque<>();
        outbox = box;
        new Thread(() -> {
            try {
                DataOutputStream out = new DataOutputStream(s.getOutputStream());
                byte[] p = new byte[13];
                while (!s.isClosed()) {
                    Message m = box.poll(1, java.util.concurrent.TimeUnit.SECONDS);
                    if (m == null) continue;
                    p[0] = (byte) m.action;
                    put(p, 1, Float.floatToIntBits(m.x));
                    put(p, 5, Float.floatToIntBits(m.y));
                    out.write(p);
                }
            } catch (IOException | InterruptedException e) {
                close(s); // the reading side notices and reconnects
            }
        }, "DeskExtend-Sender").start();
    }

    private static void put(byte[] p, int at, int v) {
        p[at] = (byte) (v >> 24); p[at + 1] = (byte) (v >> 16); p[at + 2] = (byte) (v >> 8); p[at + 3] = (byte) v;
    }

    private static void close(Socket s) {
        try { if (s != null) s.close(); } catch (IOException e) { /* already closed */ }
    }
}
