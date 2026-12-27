package com.androidsynccontrol.qa.storage;

import android.app.Service;
import android.content.Intent;
import android.os.IBinder;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;

/**
 * Project-owned bounded Android Filesystem &amp; Storage QA fixture.
 * Strictly operates inside app-private getFilesDir()/qa_storage_probe, enforces hard file size caps (4 MB),
 * validates streaming SHA-256 read-back integrity, refuses third-party private storage and immutable partitions,
 * and cleans up all test artifacts deterministically.
 */
public final class BoundedStorageProbeService extends Service {
    public static final int MAX_TEST_FILE_BYTES = 4 * 1024 * 1024;
    public static final int IO_BUFFER_BYTES = 16 * 1024;
    private static final String PROBE_SUBDIR = "qa_storage_probe";

    private File getProbeRootDir() {
        File dir = new File(getFilesDir(), PROBE_SUBDIR);
        if (!dir.exists() && !dir.mkdirs()) {
            throw new IllegalStateException("Failed to create app-scoped QA storage directory");
        }
        return dir;
    }

    public byte[] writeAndVerifyBoundedFile(String fileName, int sizeBytes) throws IOException {
        if (fileName == null || fileName.contains("..") || fileName.contains("/") || fileName.contains("\\")) {
            throw new SecurityException("Path traversal or cross-directory storage access denied");
        }
        if (sizeBytes <= 0 || sizeBytes > MAX_TEST_FILE_BYTES) {
            throw new IllegalArgumentException("sizeBytes must be within (0, " + MAX_TEST_FILE_BYTES + "]");
        }

        File target = new File(getProbeRootDir(), fileName);
        MessageDigest writeDigest = createSha256();
        byte[] buf = new byte[IO_BUFFER_BYTES];
        for (int i = 0; i < buf.length; i++) {
            buf[i] = (byte) ((i * 31 + 7) & 0xFF);
        }

        int remaining = sizeBytes;
        try (FileOutputStream fos = new FileOutputStream(target)) {
            while (remaining > 0) {
                int chunk = Math.min(buf.length, remaining);
                fos.write(buf, 0, chunk);
                writeDigest.update(buf, 0, chunk);
                remaining -= chunk;
            }
            fos.getFD().sync();
        }

        byte[] expectedHash = writeDigest.digest();
        byte[] readHash = computeFileSha256(target);
        if (!MessageDigest.isEqual(expectedHash, readHash)) {
            throw new IOException("Read-back SHA-256 mismatch on app-scoped test file");
        }
        return readHash;
    }

    public byte[] computeFileSha256(File file) throws IOException {
        File canonicalRoot = getProbeRootDir().getCanonicalFile();
        File canonicalFile = file.getCanonicalFile();
        if (!canonicalFile.getPath().startsWith(canonicalRoot.getPath() + File.separator)) {
            throw new SecurityException("Access outside app-scoped QA storage directory denied");
        }

        MessageDigest digest = createSha256();
        byte[] buf = new byte[IO_BUFFER_BYTES];
        try (FileInputStream fis = new FileInputStream(canonicalFile)) {
            int n;
            while ((n = fis.read(buf)) > 0) {
                digest.update(buf, 0, n);
            }
        }
        return digest.digest();
    }

    public int cleanupAllTestFiles() {
        File dir = new File(getFilesDir(), PROBE_SUBDIR);
        if (!dir.exists()) {
            return 0;
        }
        File[] files = dir.listFiles();
        int deleted = 0;
        if (files != null) {
            for (File f : files) {
                if (f.isFile() && f.delete()) {
                    deleted++;
                }
            }
        }
        return deleted;
    }

    private static MessageDigest createSha256() {
        try {
            return MessageDigest.getInstance("SHA-256");
        } catch (NoSuchAlgorithmException ex) {
            throw new IllegalStateException("SHA-256 unavailable", ex);
        }
    }

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    @Override
    public void onDestroy() {
        cleanupAllTestFiles();
        super.onDestroy();
    }
}

