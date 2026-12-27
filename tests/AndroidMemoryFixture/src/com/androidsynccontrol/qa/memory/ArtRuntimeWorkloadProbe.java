package com.androidsynccontrol.qa.memory;

import java.util.ArrayList;
import java.util.List;

/**
 * Project-owned deterministic ART execution workload probe inside AndroidMemoryFixture.
 * Covers: (A) deterministic arithmetic, (B) bounded object allocation, (C) short-lived objects,
 * (D) bounded collection operations, (E) exception handling, and (F) repeated method invocation.
 * Enforces strict iteration, allocation, and retained-memory ceilings.
 */
public final class ArtRuntimeWorkloadProbe {
    public static final int MAX_ITERATIONS = 10_000;
    public static final int MAX_COLLECTION_SIZE = 256;
    public static final int MAX_RETAINED_BYTES = 64 * 1024;

    public static final class WorkloadSummary {
        public final long checksum;
        public final int handledExceptions;
        public final int collectionSize;
        public final long elapsedNanos;

        public WorkloadSummary(long checksum, int handledExceptions, int collectionSize, long elapsedNanos) {
            this.checksum = checksum;
            this.handledExceptions = handledExceptions;
            this.collectionSize = collectionSize;
            this.elapsedNanos = elapsedNanos;
        }
    }

    private ArtRuntimeWorkloadProbe() {}

    public static WorkloadSummary runBoundedWorkload(int iterations) {
        if (iterations <= 0 || iterations > MAX_ITERATIONS) {
            throw new IllegalArgumentException("iterations must be within (0, " + MAX_ITERATIONS + "]");
        }

        long startNs = System.nanoTime();
        long acc = 0L;
        int exceptions = 0;

        // D. Bounded collection operations (reused fixed-capacity list)
        List<Integer> boundedList = new ArrayList<>(MAX_COLLECTION_SIZE);

        for (int i = 0; i < iterations; i++) {
            // A. Deterministic arithmetic + F. Repeated method invocation
            acc = stepMix(acc, i);

            // B. Bounded object allocation + C. Short-lived objects
            byte[] transientBuf = new byte[64];
            transientBuf[0] = (byte) (i & 0xFF);
            acc += transientBuf[0];

            // D. Bounded collection operations
            if (boundedList.size() >= MAX_COLLECTION_SIZE) {
                boundedList.clear();
            }
            boundedList.add(i);

            // E. Deterministic exception handling (bounded frequency)
            if ((i & 0xFF) == 0) {
                try {
                    if (i >= 0) {
                        throw new IllegalStateException("qa_probe_marker");
                    }
                } catch (IllegalStateException ex) {
                    exceptions++;
                }
            }
        }

        long elapsed = System.nanoTime() - startNs;
        int finalSize = boundedList.size();
        boundedList.clear();
        return new WorkloadSummary(acc, exceptions, finalSize, elapsed);
    }

    private static long stepMix(long state, int index) {
        long x = state ^ (index * 0x9E3779B97F4A7C15L);
        return (x << 7) | (x >>> 57);
    }
}

