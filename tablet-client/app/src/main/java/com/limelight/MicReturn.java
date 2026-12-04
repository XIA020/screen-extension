package com.limelight;

import android.media.AudioFormat;
import android.media.AudioRecord;
import android.media.MediaRecorder;
import android.os.Build;

import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import java.util.ArrayDeque;
import java.util.Arrays;

import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.SSLSocketFactory;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;

/**
 * Foreground-only lightweight microphone return over TLS 1.2+ on the companion TCP port.
 * Uses TDM1 magic framing, strict 128-bit certificate SHA-256 fingerprint pinning,
 * single-use 128-bit session token, and 48 kHz / 16-bit / mono 10 ms PCM frames.
 */
final class MicReturn {
    static final int MAGIC_TDM1 = 0x54444D31;
    static final byte WIRE_VERSION = 1;
    static final byte FORMAT_PCM_48K_MONO_16 = 1;
    static final byte FRAME_MS = 10;

    static final int SAMPLE_RATE = 48000;
    static final int FRAME_SAMPLES = 480;
    static final int AUDIO_PAYLOAD_BYTES = FRAME_SAMPLES * 2; // 960 bytes
    static final int AUTH_PAYLOAD_BYTES = 16;
    static final int READY_PAYLOAD_BYTES = 3;
    static final int HEADER_BYTES = 7;
    static final int MAX_QUEUE_FRAMES = 6;
    static final int SEND_STALL_TIMEOUT_MS = 200;

    static final byte FRAME_AUTH = 1;
    static final byte FRAME_READY = 2;
    static final byte FRAME_AUDIO = 3;
    static final byte FRAME_STOP = 4;
    static final byte FRAME_PING = 5;
    static final byte FRAME_PONG = 6;

    interface StatusListener {
        void onStarted();
        void onStopped(String reasonCode);
    }

    static final class WireFrame {
        final byte type;
        final int payloadLength;
        final long sequence; // unsigned 32-bit value in [0, 0xFFFFFFFFL]
        final byte[] payload;

        WireFrame(byte type, long sequence, byte[] payload) {
            this.type = type;
            this.sequence = sequence & 0xFFFFFFFFL;
            this.payload = payload == null ? new byte[0] : payload;
            this.payloadLength = this.payload.length;
        }
    }

    static boolean isValidPayloadLength(byte type, int length) {
        switch (type) {
            case FRAME_AUTH:
                return length == AUTH_PAYLOAD_BYTES;
            case FRAME_READY:
                return length == READY_PAYLOAD_BYTES;
            case FRAME_AUDIO:
                return length == AUDIO_PAYLOAD_BYTES;
            case FRAME_STOP:
            case FRAME_PING:
            case FRAME_PONG:
                return length == 0;
            default:
                return false;
        }
    }

    static long nextSequence(long currentUnsigned32) {
        return (currentUnsigned32 + 1L) & 0xFFFFFFFFL;
    }

    static byte[] encodeFrame(byte type, long sequence, byte[] payload) throws IOException {
        int len = payload == null ? 0 : payload.length;
        if (!isValidPayloadLength(type, len)) {
            throw new IOException("Invalid mic frame type or payload length");
        }
        byte[] out = new byte[HEADER_BYTES + len];
        out[0] = type;
        out[1] = (byte) ((len >>> 8) & 0xFF);
        out[2] = (byte) (len & 0xFF);
        out[3] = (byte) ((sequence >>> 24) & 0xFF);
        out[4] = (byte) ((sequence >>> 16) & 0xFF);
        out[5] = (byte) ((sequence >>> 8) & 0xFF);
        out[6] = (byte) (sequence & 0xFF);
        if (len > 0) {
            System.arraycopy(payload, 0, out, HEADER_BYTES, len);
        }
        return out;
    }

    static WireFrame readFrame(InputStream input) throws IOException {
        byte[] header = new byte[HEADER_BYTES];
        readFully(input, header, 0, HEADER_BYTES);
        byte type = header[0];
        int len = ((header[1] & 0xFF) << 8) | (header[2] & 0xFF);
        long seq = ((long) (header[3] & 0xFF) << 24)
                | ((long) (header[4] & 0xFF) << 16)
                | ((long) (header[5] & 0xFF) << 8)
                | (long) (header[6] & 0xFF);
        if (!isValidPayloadLength(type, len)) {
            throw new IOException("Rejected invalid mic wire frame");
        }
        byte[] payload = len == 0 ? new byte[0] : new byte[len];
        if (len > 0) {
            readFully(input, payload, 0, len);
        }
        return new WireFrame(type, seq, payload);
    }

    static void readFully(InputStream input, byte[] buffer, int offset, int length) throws IOException {
        int total = 0;
        while (total < length) {
            int n = input.read(buffer, offset + total, length - total);
            if (n < 0) {
                throw new EOFException("Unexpected end of mic stream");
            }
            total += n;
        }
    }

    static byte[] computeFingerprint128(byte[] certEncoded) throws GeneralSecurityException {
        MessageDigest sha = MessageDigest.getInstance("SHA-256");
        byte[] digest = sha.digest(certEncoded);
        return Arrays.copyOf(digest, 16);
    }

    static boolean matchesFingerprint128(byte[] expected16, byte[] certEncoded) {
        if (expected16 == null || expected16.length != 16 || certEncoded == null || certEncoded.length == 0) {
            return false;
        }
        try {
            byte[] actual = computeFingerprint128(certEncoded);
            int diff = 0;
            for (int i = 0; i < 16; i++) {
                diff |= (expected16[i] ^ actual[i]);
            }
            return diff == 0;
        } catch (GeneralSecurityException e) {
            return false;
        }
    }

    static SSLContext createPinnedSslContext(final byte[] expectedFingerprint128) throws GeneralSecurityException {
        if (expectedFingerprint128 == null || expectedFingerprint128.length != 16) {
            throw new GeneralSecurityException("Invalid 128-bit certificate fingerprint");
        }
        final byte[] pinned = Arrays.copyOf(expectedFingerprint128, 16);
        TrustManager[] trustManagers = new TrustManager[] {
                new X509TrustManager() {
                    @Override
                    public void checkClientTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                        throw new CertificateException("Client authentication is not supported");
                    }

                    @Override
                    public void checkServerTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                        if (chain == null || chain.length == 0 || chain[0] == null) {
                            throw new CertificateException("Empty peer certificate chain");
                        }
                        if (!matchesFingerprint128(pinned, chain[0].getEncoded())) {
                            throw new CertificateException("Pinned server certificate fingerprint mismatch");
                        }
                    }

                    @Override
                    public X509Certificate[] getAcceptedIssuers() {
                        return new X509Certificate[0];
                    }
                }
        };
        SSLContext sslContext = SSLContext.getInstance("TLSv1.2");
        sslContext.init(null, trustManagers, new SecureRandom());
        return sslContext;
    }

    /**
     * Bounded PCM frame queue (max 6 frames = 60 ms). Drops oldest frame BEFORE
     * sequence assignment so wire sequence numbers remain strictly monotonic.
     */
    static final class FrameQueue {
        private final ArrayDeque<byte[]> queue = new ArrayDeque<>();
        private final int capacity;
        private long droppedFrames;
        private boolean closed;

        FrameQueue(int capacity) {
            this.capacity = capacity;
        }

        synchronized void offer(byte[] frame) {
            if (closed || frame == null || frame.length != AUDIO_PAYLOAD_BYTES) {
                return;
            }
            while (queue.size() >= capacity) {
                byte[] old = queue.pollFirst();
                if (old != null) Arrays.fill(old, (byte) 0);
                droppedFrames++;
            }
            queue.offerLast(Arrays.copyOf(frame, frame.length));
            notifyAll();
        }

        synchronized byte[] take(long timeoutMs) throws InterruptedException {
            long deadline = System.currentTimeMillis() + timeoutMs;
            while (!closed && queue.isEmpty()) {
                long remaining = deadline - System.currentTimeMillis();
                if (remaining <= 0) return null;
                wait(remaining);
            }
            if (closed) return null;
            return queue.pollFirst();
        }

        synchronized void closeAndClear() {
            closed = true;
            while (!queue.isEmpty()) {
                byte[] old = queue.pollFirst();
                if (old != null) Arrays.fill(old, (byte) 0);
            }
            notifyAll();
        }

        synchronized int size() {
            return queue.size();
        }

        synchronized long getDroppedFrames() {
            return droppedFrames;
        }
    }

    /**
     * Pure state machine governing consent, Android RECORD_AUDIO permission,
     * foreground lifecycle, and guaranteed cleanup. Tested directly in MicReturnTest.
     */
    static final class SessionController {
        enum State {
            IDLE,
            AWAITING_USER_CONSENT,
            AWAITING_SYSTEM_PERMISSION,
            STREAMING
        }

        private State state = State.IDLE;
        private boolean foreground = true;
        private byte[] pendingFingerprint;
        private byte[] pendingToken;
        private int releaseCount;
        private int deniedReplyCount;

        synchronized State getState() {
            return state;
        }

        synchronized int getReleaseCount() {
            return releaseCount;
        }

        synchronized int getDeniedReplyCount() {
            return deniedReplyCount;
        }

        synchronized boolean onRemoteRequest(byte[] certFingerprint128, byte[] token128) {
            if (!foreground || certFingerprint128 == null || certFingerprint128.length != 16
                    || token128 == null || token128.length != 16) {
                deniedReplyCount++;
                return false;
            }
            clearPendingCredentials();
            if (state == State.STREAMING) {
                releaseCount++;
            }
            pendingFingerprint = Arrays.copyOf(certFingerprint128, 16);
            pendingToken = Arrays.copyOf(token128, 16);
            state = State.AWAITING_USER_CONSENT;
            return true;
        }

        synchronized boolean onUserAllow(boolean hasRecordAudioPermission) {
            if (state != State.AWAITING_USER_CONSENT || !foreground) {
                return false;
            }
            if (hasRecordAudioPermission) {
                state = State.STREAMING;
                return true;
            }
            state = State.AWAITING_SYSTEM_PERMISSION;
            return false;
        }

        synchronized void onUserDeny() {
            if (state == State.AWAITING_USER_CONSENT || state == State.AWAITING_SYSTEM_PERMISSION) {
                clearPendingCredentials();
                state = State.IDLE;
                deniedReplyCount++;
            }
        }

        synchronized boolean onPermissionResult(boolean granted) {
            if (state != State.AWAITING_SYSTEM_PERMISSION) {
                return false;
            }
            if (granted && foreground) {
                state = State.STREAMING;
                return true;
            }
            clearPendingCredentials();
            state = State.IDLE;
            deniedReplyCount++;
            return false;
        }

        synchronized void onForegroundChanged(boolean inForeground) {
            foreground = inForeground;
            if (!inForeground) {
                if (state == State.STREAMING) {
                    releaseCount++;
                    clearPendingCredentials();
                    state = State.IDLE;
                } else if (state == State.AWAITING_USER_CONSENT) {
                    clearPendingCredentials();
                    state = State.IDLE;
                    deniedReplyCount++;
                }
            }
        }

        synchronized void onStopRequested() {
            if (state == State.STREAMING) {
                releaseCount++;
            }
            clearPendingCredentials();
            state = State.IDLE;
        }

        synchronized byte[] consumeFingerprint() {
            return pendingFingerprint == null ? null : Arrays.copyOf(pendingFingerprint, 16);
        }

        synchronized byte[] consumeToken() {
            if (pendingToken == null) return null;
            byte[] copy = Arrays.copyOf(pendingToken, 16);
            Arrays.fill(pendingToken, (byte) 0);
            pendingToken = null;
            return copy;
        }

        private void clearPendingCredentials() {
            if (pendingFingerprint != null) {
                Arrays.fill(pendingFingerprint, (byte) 0);
                pendingFingerprint = null;
            }
            if (pendingToken != null) {
                Arrays.fill(pendingToken, (byte) 0);
                pendingToken = null;
            }
        }
    }

    private final String host;
    private final int port;
    private final byte[] certFingerprint128;
    private final byte[] token128;
    private final StatusListener listener;
    private final FrameQueue queue = new FrameQueue(MAX_QUEUE_FRAMES);

    private volatile boolean stopped;
    private volatile Socket rawSocket;
    private volatile SSLSocket sslSocket;
    private volatile AudioRecord audioRecord;
    private Thread senderThread;
    private Thread captureThread;
    private volatile long activeWriteStartedMs;

    MicReturn(String host, int streamPort, byte[] certFingerprint128, byte[] token128, StatusListener listener) {
        this.host = host;
        this.port = CameraReturn.companionPort(streamPort);
        this.certFingerprint128 = Arrays.copyOf(certFingerprint128, certFingerprint128.length);
        this.token128 = Arrays.copyOf(token128, token128.length);
        this.listener = listener;
    }

    static boolean isSupportedAndroidVersion() {
        return Build.VERSION.SDK_INT >= 23;
    }

    void start() {
        senderThread = new Thread(this::runSender, "mic-return-sender");
        senderThread.start();
    }

    void stop() {
        if (stopped) return;
        stopped = true;
        queue.closeAndClear();
        SSLSocket tls = sslSocket;
        if (tls != null) {
            try {
                OutputStream out = tls.getOutputStream();
                out.write(encodeFrame(FRAME_STOP, 0, null));
                out.flush();
            } catch (IOException ignored) {
            }
        }
        closeSockets();
        releaseAudioRecord();
        Arrays.fill(token128, (byte) 0);
    }

    private void runSender() {
        String stopReason = null;
        Thread stallWatchdog = null;
        try {
            if (!isSupportedAndroidVersion()) {
                stopReason = "protocol_unsupported";
                return;
            }
            Socket plain = new Socket();
            rawSocket = plain;
            plain.setTcpNoDelay(true);
            plain.connect(new InetSocketAddress(host, port), 2500);
            plain.setSoTimeout(3000);

            OutputStream plainOut = plain.getOutputStream();
            plainOut.write(new byte[] { 'T', 'D', 'M', '1' });
            plainOut.flush();

            SSLContext sslContext = createPinnedSslContext(certFingerprint128);
            SSLSocketFactory factory = sslContext.getSocketFactory();
            SSLSocket tls = (SSLSocket) factory.createSocket(plain, host, port, true);
            sslSocket = tls;
            tls.setTcpNoDelay(true);
            tls.setSoTimeout(3000);
            tls.setEnabledProtocols(filterTls12Plus(tls.getSupportedProtocols()));
            tls.startHandshake();

            OutputStream tlsOut = tls.getOutputStream();
            InputStream tlsIn = tls.getInputStream();

            tlsOut.write(encodeFrame(FRAME_AUTH, 0, token128));
            tlsOut.flush();
            Arrays.fill(token128, (byte) 0);

            WireFrame ready = readFrame(tlsIn);
            if (ready.type != FRAME_READY || ready.payloadLength != READY_PAYLOAD_BYTES
                    || ready.payload[0] != WIRE_VERSION
                    || ready.payload[1] != FORMAT_PCM_48K_MONO_16
                    || ready.payload[2] != FRAME_MS) {
                stopReason = "protocol_unsupported";
                return;
            }

            AudioRecord recorder = openAudioRecord();
            if (recorder == null) {
                stopReason = "format_mismatch";
                return;
            }
            audioRecord = recorder;
            recorder.startRecording();

            if (listener != null && !stopped) {
                listener.onStarted();
            }

            // Reader thread listens for server Stop / Ping without blocking sender loop.
            Thread readerThread = new Thread(() -> runReader(tlsIn, tlsOut), "mic-return-reader");
            readerThread.start();

            // Capture thread isolated from network I/O.
            captureThread = new Thread(() -> runCapture(recorder), "mic-return-capture");
            captureThread.start();

            // Send stall watchdog: close socket if a send blocks > 200 ms.
            stallWatchdog = new Thread(() -> {
                while (!stopped) {
                    long started = activeWriteStartedMs;
                    if (started != 0 && System.currentTimeMillis() - started > SEND_STALL_TIMEOUT_MS) {
                        closeSockets();
                        return;
                    }
                    try {
                        Thread.sleep(50);
                    } catch (InterruptedException ignored) {
                        return;
                    }
                }
            }, "mic-return-watchdog");
            stallWatchdog.start();

            long seq = 1L;
            while (!stopped) {
                byte[] pcm = queue.take(150);
                if (stopped) break;
                if (pcm == null) continue;
                byte[] wire = encodeFrame(FRAME_AUDIO, seq, pcm);
                Arrays.fill(pcm, (byte) 0);
                seq = nextSequence(seq);
                activeWriteStartedMs = System.currentTimeMillis();
                try {
                    synchronized (tlsOut) {
                        tlsOut.write(wire);
                        tlsOut.flush();
                    }
                } finally {
                    activeWriteStartedMs = 0;
                }
            }
        } catch (GeneralSecurityException e) {
            stopReason = "auth_rejected";
        } catch (IOException | InterruptedException | RuntimeException e) {
            if (!stopped) stopReason = "device_invalidated";
        } finally {
            stopped = true;
            queue.closeAndClear();
            closeSockets();
            releaseAudioRecord();
            if (stallWatchdog != null) stallWatchdog.interrupt();
            if (listener != null) {
                listener.onStopped(stopReason);
            }
        }
    }

    private void runReader(InputStream tlsIn, OutputStream tlsOut) {
        try {
            SSLSocket tls = sslSocket;
            if (tls != null) tls.setSoTimeout(0);
            while (!stopped) {
                WireFrame frame = readFrame(tlsIn);
                if (frame.type == FRAME_STOP) {
                    stop();
                    return;
                } else if (frame.type == FRAME_PING) {
                    byte[] pong = encodeFrame(FRAME_PONG, frame.sequence, null);
                    synchronized (tlsOut) {
                        tlsOut.write(pong);
                        tlsOut.flush();
                    }
                }
            }
        } catch (IOException ignored) {
            stop();
        }
    }

    private void runCapture(AudioRecord recorder) {
        byte[] frame = new byte[AUDIO_PAYLOAD_BYTES];
        try {
            while (!stopped) {
                int filled = 0;
                while (filled < AUDIO_PAYLOAD_BYTES && !stopped) {
                    int n = recorder.read(frame, filled, AUDIO_PAYLOAD_BYTES - filled);
                    if (n < 0) {
                        stop();
                        return;
                    }
                    if (n == 0) {
                        Thread.sleep(2);
                        continue;
                    }
                    filled += n;
                }
                if (filled == AUDIO_PAYLOAD_BYTES && !stopped) {
                    queue.offer(frame);
                }
            }
        } catch (InterruptedException | RuntimeException ignored) {
            stop();
        } finally {
            Arrays.fill(frame, (byte) 0);
        }
    }

    private static AudioRecord openAudioRecord() {
        int minBuffer = AudioRecord.getMinBufferSize(
                SAMPLE_RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT);
        if (minBuffer <= 0) return null;
        int bufferBytes = Math.max(minBuffer, AUDIO_PAYLOAD_BYTES * 4);
        AudioRecord record = new AudioRecord(
                MediaRecorder.AudioSource.VOICE_COMMUNICATION,
                SAMPLE_RATE,
                AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT,
                bufferBytes);
        if (record.getState() != AudioRecord.STATE_INITIALIZED) {
            record.release();
            record = new AudioRecord(
                    MediaRecorder.AudioSource.MIC,
                    SAMPLE_RATE,
                    AudioFormat.CHANNEL_IN_MONO,
                    AudioFormat.ENCODING_PCM_16BIT,
                    bufferBytes);
            if (record.getState() != AudioRecord.STATE_INITIALIZED) {
                record.release();
                return null;
            }
        }
        return record;
    }

    private static String[] filterTls12Plus(String[] supported) {
        if (supported == null) return new String[] { "TLSv1.2" };
        ArrayDeque<String> allowed = new ArrayDeque<>();
        for (String p : supported) {
            if ("TLSv1.2".equals(p) || "TLSv1.3".equals(p)) {
                allowed.add(p);
            }
        }
        return allowed.isEmpty() ? new String[] { "TLSv1.2" } : allowed.toArray(new String[0]);
    }

    private void closeSockets() {
        SSLSocket tls = sslSocket;
        sslSocket = null;
        if (tls != null) {
            try { tls.close(); } catch (IOException ignored) { }
        }
        Socket plain = rawSocket;
        rawSocket = null;
        if (plain != null) {
            try { plain.close(); } catch (IOException ignored) { }
        }
    }

    private void releaseAudioRecord() {
        AudioRecord record = audioRecord;
        audioRecord = null;
        if (record != null) {
            try {
                if (record.getRecordingState() == AudioRecord.RECORDSTATE_RECORDING) {
                    record.stop();
                }
            } catch (IllegalStateException ignored) {
            } finally {
                record.release();
            }
        }
    }
}
