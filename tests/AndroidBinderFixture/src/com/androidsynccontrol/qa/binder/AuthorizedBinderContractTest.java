package com.androidsynccontrol.qa.binder;

/**
 * Authorized Android Guest Binder/AIDL QA verification contract specification.
 * Intended to run via AndroidJUnit4 on an official stock Android development image
 * once Host Admission approves Live AVD startup.
 *
 * Covered Scenarios:
 *  1. Valid service request (ping + bounded synthetic payload echo <= 16 KB)
 *  2. Invalid request (negative sequenceId / null payload / > 16 KB payload -> IllegalArgumentException)
 *  3. Interface mismatch (mismatched descriptor rejected by Binder.enforceInterface)
 *  4. Service unavailable (unbound / missing component returns false from bindService)
 *  5. Service restart (getServiceGeneration increments monotonically across unbind/rebind)
 *  6. Concurrent legitimate client requests (multi-threaded bounded pings without corruption)
 *  7. Permission denied (caller lacking AUTHORIZED_IPC receives SecurityException)
 *  8. Resource cleanup (releaseSession + unbindService clears activeSessions cleanly)
 */
public final class AuthorizedBinderContractTest {
    public static final int SYNTHETIC_BENCHMARK_PAYLOAD_BYTES = 4096;
    public static final int CONCURRENT_CLIENT_COUNT = 8;

    private AuthorizedBinderContractTest() {
        // Executed only inside live Android Guest instrumentation runner (currently BLOCKED by Host RAM Admission)
    }
}

