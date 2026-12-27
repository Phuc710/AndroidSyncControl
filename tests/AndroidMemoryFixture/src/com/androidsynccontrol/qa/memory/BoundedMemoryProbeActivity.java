package com.androidsynccontrol.qa.memory;

import android.app.Activity;
import android.content.ComponentCallbacks2;
import android.os.Debug;
import java.nio.ByteBuffer;
import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Project-owned minimal Android QA fixture for bounded managed &amp; native heap verification.
 * Enforces strict allocation ceilings (16 MB managed / 16 MB native), safe emergency stop on
 * ComponentCallbacks2 memory-pressure notifications, and deterministic lifecycle cleanup.
 * Never attempts to exhaust Host or Guest RAM.
 */
public final class BoundedMemoryProbeActivity extends Activity {
    public static final int MAX_MANAGED_ALLOCATION_BYTES = 16 * 1024 * 1024;
    public static final int MAX_NATIVE_ALLOCATION_BYTES = 16 * 1024 * 1024;
    public static final int CHUNK_SIZE_BYTES = 1024 * 1024;

    private final Object lock = new Object();
    private final List<byte[]> managedChunks = new ArrayList<>();
    private final List<ByteBuffer> nativeChunks = new ArrayList<>();
    private final AtomicBoolean stopRequested = new AtomicBoolean(false);
    private volatile int lastTrimLevel = -1;

    public int allocateManagedBounded(int requestedBytes) {
        if (requestedBytes <= 0 || requestedBytes > MAX_MANAGED_ALLOCATION_BYTES) {
            throw new IllegalArgumentException(
                "requestedBytes must be within (0, " + MAX_MANAGED_ALLOCATION_BYTES + "]");
        }
        int allocated = 0;
        synchronized (lock) {
            while (allocated < requestedBytes && !stopRequested.get()) {
                int step = Math.min(CHUNK_SIZE_BYTES, requestedBytes - allocated);
                byte[] chunk = new byte[step];
                // Touch first and last byte to commit pages without excessive CPU burn
                chunk[0] = 1;
                chunk[step - 1] = 1;
                managedChunks.add(chunk);
                allocated += step;
            }
        }
        return allocated;
    }

    public int allocateNativeBounded(int requestedBytes) {
        if (requestedBytes <= 0 || requestedBytes > MAX_NATIVE_ALLOCATION_BYTES) {
            throw new IllegalArgumentException(
                "requestedBytes must be within (0, " + MAX_NATIVE_ALLOCATION_BYTES + "]");
        }
        int allocated = 0;
        synchronized (lock) {
            while (allocated < requestedBytes && !stopRequested.get()) {
                int step = Math.min(CHUNK_SIZE_BYTES, requestedBytes - allocated);
                ByteBuffer direct = ByteBuffer.allocateDirect(step);
                direct.put(0, (byte) 1);
                direct.put(step - 1, (byte) 1);
                nativeChunks.add(direct);
                allocated += step;
            }
        }
        return allocated;
    }

    public long captureManagedHeapUsedBytes() {
        Runtime rt = Runtime.getRuntime();
        return rt.totalMemory() - rt.freeMemory();
    }

    public long captureNativeHeapAllocatedBytes() {
        return Debug.getNativeHeapAllocatedSize();
    }

    public int getLastTrimLevel() {
        return lastTrimLevel;
    }

    public void requestEmergencyStop() {
        stopRequested.set(true);
        releaseAll();
    }

    public void releaseAll() {
        synchronized (lock) {
            managedChunks.clear();
            nativeChunks.clear();
        }
    }

    @Override
    public void onTrimMemory(int level) {
        super.onTrimMemory(level);
        lastTrimLevel = level;
        if (level >= ComponentCallbacks2.TRIM_MEMORY_RUNNING_LOW) {
            stopRequested.set(true);
            releaseAll();
        }
    }

    @Override
    public void onLowMemory() {
        super.onLowMemory();
        lastTrimLevel = ComponentCallbacks2.TRIM_MEMORY_COMPLETE;
        stopRequested.set(true);
        releaseAll();
    }

    @Override
    protected void onStop() {
        releaseAll();
        super.onStop();
    }

    @Override
    protected void onDestroy() {
        stopRequested.set(true);
        releaseAll();
        super.onDestroy();
    }
}

