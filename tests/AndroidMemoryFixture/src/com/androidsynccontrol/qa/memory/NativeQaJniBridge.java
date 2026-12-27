package com.androidsynccontrol.qa.memory;

import java.util.concurrent.atomic.AtomicLong;

/**
 * Project-owned typed JNI bridge contract paired with libnative_qa_fixture.so.
 * Enforces bounded array lengths, explicit thread-safe AutoCloseable ownership, and zero global state.
 */
public final class NativeQaJniBridge {
    public static final int CONTRACT_ABI_VERSION = 1;
    public static final int MAX_ARRAY_ELEMENTS = 4096;
    public static final int MAX_BUFFER_BYTES = 64 * 1024;

    private static volatile boolean libraryLoaded = false;

    private NativeQaJniBridge() {}

    public static synchronized void ensureLoaded() {
        if (!libraryLoaded) {
            System.loadLibrary("native_qa_fixture");
            libraryLoaded = true;
        }
    }

    public static native int nativeGetContractAbiVersion();

    public static native int nativeComputeChecksum(long sequence, long valueSum);

    public static native long nativeAccumulateBounded(int[] values);

    public static native long nativeAllocateOwnedBuffer(int capacityBytes);

    public static native int nativeGetBufferCapacity(long handle);

    public static native void nativeReleaseOwnedBuffer(long handle);

    public static final class OwnedNativeBuffer implements AutoCloseable {
        private final AtomicLong handle = new AtomicLong(0L);

        public OwnedNativeBuffer(int capacityBytes) {
            if (capacityBytes <= 0 || capacityBytes > MAX_BUFFER_BYTES) {
                throw new IllegalArgumentException("capacityBytes out of range");
            }
            ensureLoaded();
            long h = nativeAllocateOwnedBuffer(capacityBytes);
            if (h == 0L) {
                throw new IllegalStateException("Native buffer allocation failed");
            }
            this.handle.set(h);
        }

        public int capacity() {
            long h = handle.get();
            return h == 0L ? 0 : nativeGetBufferCapacity(h);
        }

        @Override
        public void close() {
            long h = handle.getAndSet(0L);
            if (h != 0L) {
                nativeReleaseOwnedBuffer(h);
            }
        }
    }
}

