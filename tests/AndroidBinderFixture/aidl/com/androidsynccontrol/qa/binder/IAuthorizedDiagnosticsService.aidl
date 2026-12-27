package com.androidsynccontrol.qa.binder;

/**
 * Project-owned authorized AIDL contract for Binder IPC development &amp; QA validation.
 * Strictly bounded synthetic payloads (<= 16 KB); no user PII, no third-party app hooks.
 */
interface IAuthorizedDiagnosticsService {
    /** Verifies live Binder transaction roundtrip with caller-supplied sequence token. */
    long ping(long sequenceId);

    /** Echoes a bounded synthetic byte payload (<= 16,384 bytes) to validate parcel integrity. */
    byte[] echoBoundedPayload(in byte[] payload);

    /** Returns monotonic service startup generation to verify service restart recovery. */
    int getServiceGeneration();

    /** Explicitly releases client session resources allocated during QA verification. */
    boolean releaseSession(String sessionId);
}

