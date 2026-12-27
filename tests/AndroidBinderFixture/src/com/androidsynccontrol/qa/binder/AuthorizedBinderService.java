package com.androidsynccontrol.qa.binder;

import android.app.Service;
import android.content.Intent;
import android.os.IBinder;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * Minimal project-owned Binder Service for authorized Android QA verification.
 * Enforces signature permission, bounded payload cap (16 KB), and deterministic session cleanup.
 */
public final class AuthorizedBinderService extends Service {
    public static final String REQUIRED_PERMISSION = "com.androidsynccontrol.qa.permission.AUTHORIZED_IPC";
    public static final int MAX_PAYLOAD_BYTES = 16 * 1024;
    private static final AtomicInteger GENERATION = new AtomicInteger(0);

    private final Set<String> activeSessions = ConcurrentHashMap.newKeySet();
    private int currentGeneration;

    @Override
    public void onCreate() {
        super.onCreate();
        currentGeneration = GENERATION.incrementAndGet();
    }

    private final IAuthorizedDiagnosticsService.Stub binder = new IAuthorizedDiagnosticsService.Stub() {
        @Override
        public long ping(long sequenceId) {
            enforceCallingPermission(REQUIRED_PERMISSION, "Unauthorized Binder ping denied");
            if (sequenceId < 0) {
                throw new IllegalArgumentException("sequenceId must be non-negative");
            }
            return sequenceId;
        }

        @Override
        public byte[] echoBoundedPayload(byte[] payload) {
            enforceCallingPermission(REQUIRED_PERMISSION, "Unauthorized Binder echo denied");
            if (payload == null) {
                throw new IllegalArgumentException("payload must not be null");
            }
            if (payload.length > MAX_PAYLOAD_BYTES) {
                throw new IllegalArgumentException("payload exceeds MAX_PAYLOAD_BYTES (" + MAX_PAYLOAD_BYTES + ")");
            }
            byte[] copy = new byte[payload.length];
            System.arraycopy(payload, 0, copy, 0, payload.length);
            return copy;
        }

        @Override
        public int getServiceGeneration() {
            enforceCallingPermission(REQUIRED_PERMISSION, "Unauthorized generation query denied");
            return currentGeneration;
        }

        @Override
        public boolean releaseSession(String sessionId) {
            enforceCallingPermission(REQUIRED_PERMISSION, "Unauthorized session release denied");
            if (sessionId == null || sessionId.isEmpty()) {
                return false;
            }
            activeSessions.remove(sessionId);
            return true;
        }
    };

    @Override
    public IBinder onBind(Intent intent) {
        return binder;
    }

    @Override
    public boolean onUnbind(Intent intent) {
        activeSessions.clear();
        return false;
    }

    @Override
    public void onDestroy() {
        activeSessions.clear();
        super.onDestroy();
    }
}

