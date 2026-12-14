package com.limelight;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.util.Arrays;

/**
 * Offline unit test suite for MicReturn wire codec, fragmentation/coalescing,
 * 32-bit sequence wraparound, bounded queue dropping, certificate fingerprint pinning,
 * and foreground consent/permission/background-stop state machine.
 */
public final class MicReturnTest {
    private static int passed = 0;

    private static void check(boolean condition, String label) {
        if (!condition) {
            throw new AssertionError("FAIL: " + label);
        }
        passed++;
        System.out.println("PASS " + label);
    }

    public static void testEncodeDecodeAndCoalescedFragmentedStream() throws Exception {
        byte[] authToken = new byte[16];
        for (int i = 0; i < 16; i++) authToken[i] = (byte) (0xA0 + i);
        byte[] pcm = new byte[MicReturn.AUDIO_PAYLOAD_BYTES];
        for (int i = 0; i < pcm.length; i++) pcm[i] = (byte) (i & 0xFF);

        ByteArrayOutputStream wire = new ByteArrayOutputStream();
        wire.write(MicReturn.encodeFrame(MicReturn.FRAME_AUTH, 0L, authToken));
        wire.write(MicReturn.encodeFrame(MicReturn.FRAME_AUDIO, 0xFFFFFFFFL, pcm));
        wire.write(MicReturn.encodeFrame(MicReturn.FRAME_PING, 0L, null));
        wire.write(MicReturn.encodeFrame(MicReturn.FRAME_STOP, 1L, null));
        byte[] allBytes = wire.toByteArray();

        // Feed 1 byte at a time to simulate extreme TCP fragmentation over coalesced frames.
        InputStream oneByteAtATime = new InputStream() {
            int pos = 0;
            @Override
            public int read() {
                return pos < allBytes.length ? (allBytes[pos++] & 0xFF) : -1;
            }
            @Override
            public int read(byte[] b, int off, int len) {
                if (pos >= allBytes.length) return -1;
                b[off] = allBytes[pos++];
                return 1;
            }
        };

        MicReturn.WireFrame f1 = MicReturn.readFrame(oneByteAtATime);
        check(f1.type == MicReturn.FRAME_AUTH && f1.sequence == 0L && Arrays.equals(f1.payload, authToken),
                "decode fragmented Auth frame");

        MicReturn.WireFrame f2 = MicReturn.readFrame(oneByteAtATime);
        check(f2.type == MicReturn.FRAME_AUDIO && f2.sequence == 0xFFFFFFFFL && Arrays.equals(f2.payload, pcm),
                "decode fragmented Audio 960-byte frame at 0xFFFFFFFF");

        long wrapped = MicReturn.nextSequence(f2.sequence);
        check(wrapped == 0L, "32-bit unsigned sequence wraps from 0xFFFFFFFF to 0");

        MicReturn.WireFrame f3 = MicReturn.readFrame(oneByteAtATime);
        check(f3.type == MicReturn.FRAME_PING && f3.payloadLength == 0 && f3.sequence == wrapped,
                "decode coalesced Ping frame after wrap");

        MicReturn.WireFrame f4 = MicReturn.readFrame(oneByteAtATime);
        check(f4.type == MicReturn.FRAME_STOP && f4.payloadLength == 0 && f4.sequence == 1L,
                "decode coalesced Stop frame");
    }

    public static void testRejectInvalidFrames() {
        boolean rejectedLength = false;
        try {
            MicReturn.encodeFrame(MicReturn.FRAME_AUDIO, 1L, new byte[100]);
        } catch (IOException expected) {
            rejectedLength = true;
        }
        check(rejectedLength, "reject Audio frame with non-960 payload length");

        boolean rejectedType = false;
        try {
            byte[] badHeader = new byte[] { 99, 0, 0, 0, 0, 0, 1 };
            MicReturn.readFrame(new ByteArrayInputStream(badHeader));
        } catch (IOException expected) {
            rejectedType = true;
        }
        check(rejectedType, "reject unknown wire frame type");

        boolean rejectedStopWithPayload = false;
        try {
            byte[] badStop = new byte[] { MicReturn.FRAME_STOP, 0, 4, 0, 0, 0, 1, 1, 2, 3, 4 };
            MicReturn.readFrame(new ByteArrayInputStream(badStop));
        } catch (IOException expected) {
            rejectedStopWithPayload = true;
        }
        check(rejectedStopWithPayload, "reject Stop frame with non-zero length");
    }

    public static void testBoundedQueueDropsOldestBeforeSequencing() throws Exception {
        MicReturn.FrameQueue queue = new MicReturn.FrameQueue(MicReturn.MAX_QUEUE_FRAMES);
        for (int i = 0; i < 10; i++) {
            byte[] frame = new byte[MicReturn.AUDIO_PAYLOAD_BYTES];
            frame[0] = (byte) i;
            queue.offer(frame);
        }
        check(queue.size() == 6 && queue.getDroppedFrames() == 4,
                "bounded 6-frame queue drops 4 oldest frames");
        byte[] first = queue.take(50);
        check(first != null && first[0] == 4,
                "oldest surviving frame after drop is index 4");
        queue.closeAndClear();
        check(queue.size() == 0, "closeAndClear empties queue");
    }

    public static void testFingerprintPinning() throws Exception {
        byte[] fakeCert = "tablet-display-test-cert-der-bytes".getBytes("UTF-8");
        byte[] fp128 = MicReturn.computeFingerprint128(fakeCert);
        check(fp128.length == 16 && MicReturn.matchesFingerprint128(fp128, fakeCert),
                "128-bit SHA-256 fingerprint pinning matches exact certificate");

        byte[] wrongFp = Arrays.copyOf(fp128, 16);
        wrongFp[15] ^= 0x01;
        check(!MicReturn.matchesFingerprint128(wrongFp, fakeCert),
                "128-bit SHA-256 fingerprint pinning rejects mismatched certificate");
    }

    public static void testConsentPermissionAndLifecycleStateMachine() {
        byte[] fp = new byte[16];
        byte[] tok = new byte[16];
        Arrays.fill(fp, (byte) 0x11);
        Arrays.fill(tok, (byte) 0x22);

        MicReturn.SessionController ctrl = new MicReturn.SessionController();
        check(ctrl.getState() == MicReturn.SessionController.State.IDLE, "initial state is IDLE");

        // User denies consent
        check(ctrl.onRemoteRequest(fp, tok), "foreground request enters consent state");
        check(ctrl.getState() == MicReturn.SessionController.State.AWAITING_USER_CONSENT, "state is AWAITING_USER_CONSENT");
        ctrl.onUserDeny();
        check(ctrl.getState() == MicReturn.SessionController.State.IDLE && ctrl.getDeniedReplyCount() == 1,
                "user denial returns to IDLE and notifies host");

        // User allows -> needs system RECORD_AUDIO permission -> user denies system permission
        check(ctrl.onRemoteRequest(fp, tok), "second request enters consent state");
        check(!ctrl.onUserAllow(false) && ctrl.getState() == MicReturn.SessionController.State.AWAITING_SYSTEM_PERMISSION,
                "allow without RECORD_AUDIO awaits system permission");
        check(!ctrl.onPermissionResult(false) && ctrl.getState() == MicReturn.SessionController.State.IDLE
                && ctrl.getDeniedReplyCount() == 2,
                "system permission denial returns to IDLE and notifies host");

        // User allows -> permission granted -> streaming -> background stops & releases immediately
        check(ctrl.onRemoteRequest(fp, tok), "third request enters consent state");
        ctrl.onUserAllow(false);
        check(ctrl.onPermissionResult(true) && ctrl.getState() == MicReturn.SessionController.State.STREAMING,
                "system permission grant transitions to STREAMING");
        ctrl.onForegroundChanged(false);
        check(ctrl.getState() == MicReturn.SessionController.State.IDLE && ctrl.getReleaseCount() == 1,
                "leaving foreground stops capture and releases microphone");

        // Request while backgrounded is rejected immediately
        check(!ctrl.onRemoteRequest(fp, tok) && ctrl.getDeniedReplyCount() == 3,
                "background request is rejected immediately");

        // Back to foreground -> streaming -> remote stop releases cleanly
        ctrl.onForegroundChanged(true);
        check(ctrl.onRemoteRequest(fp, tok) && ctrl.onUserAllow(true)
                && ctrl.getState() == MicReturn.SessionController.State.STREAMING,
                "foreground allow with existing permission enters STREAMING directly");
        ctrl.onStopRequested();
        check(ctrl.getState() == MicReturn.SessionController.State.IDLE && ctrl.getReleaseCount() == 2,
                "stop request transitions to IDLE and releases microphone");
    }

    public static void main(String[] args) throws Exception {
        testEncodeDecodeAndCoalescedFragmentedStream();
        testRejectInvalidFrames();
        testBoundedQueueDropsOldestBeforeSequencing();
        testFingerprintPinning();
        testConsentPermissionAndLifecycleStateMachine();
        System.out.println("ANDROID_MIC_TESTS_TOTAL " + passed + " PASS");
    }
}
