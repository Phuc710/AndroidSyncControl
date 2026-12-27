# `AntiDetectEmulator` — Local PC Anti-Detect Android Emulator (Senior Blueprint)

Dự án xây dựng **Android Emulator Anti-Detect chạy local trên PC Windows (1 người dùng)** đạt chuẩn vượt kiểm tra phần cứng/root/emulator (`CPU-Z`, `RootBeer`, `KeyMint/TEE`, `SELinux Enforcing`, `Google Play Store`, `Shopee DRE`), hỗ trợ **3 hệ Chipset Profile (Snapdragon / MediaTek / Exynos)**, **GPU mượt không treo**, **Cảm biến & Pin chân thực**, **Virtual Camera (VCam)** và **Quản lý Profile 1-Click**.

---

## 1. Cấu Trúc Thư Mục Dự Án

```text
AntiDetectEmulator/
├── README.md                                        # Kiến trúc tổng thể & lộ trình 10 tasks
├── profiles/                                        # Bộ Profile 3 dòng Chipset chuẩn JSON
│   ├── snapdragon_sm8550.json                       # Qualcomm Snapdragon 8 Gen 2 (Adreno 740)
│   ├── mediatek_dimensity9200.json                  # MediaTek Dimensity 9200 (Mali-G715)
│   └── exynos_2400.json                             # Samsung Exynos 2400 (Xclipse 940)
└── tasks/                                           # 10 Task chi tiết (SC-11/SC-12, mỗi file 1 hạng mục)
    ├── TASK-01_host_env_and_sdk_setup.md            # Môi trường Windows, WHPX/GPU, Android SDK & AVD
    ├── TASK-02_kernel_su_and_susfs_build.md         # GKI KernelSU/ReSukiSU + SUSFS + SELinux Enforcing
    ├── TASK-03_no_emulator_and_cpufreq_spoof.md     # NoEmulator + ẩn goldfish/ranchu + fix 0 MHz CPU-Z
    ├── TASK-04_gpu_driver_and_gl_renderer_spoof.md  # Host GPU Vulkan/ANGLE + spoof Adreno/Mali/Xclipse
    ├── TASK-05_keymint_tee_rkp_and_playstore.md     # Zygisk Next + TrickyStore + PIF + Google Play Store
    ├── TASK-06_chipset_profile_manager.md           # Profile Manager 3 chipset + SSAID/GAID/Snapshot
    ├── TASK-07_sensor_and_battery_simulator.md      # Daemon mô phỏng cảm biến chuyển động & pin tự nhiên
    ├── TASK-08_virtual_camera_vcam_integration.md   # VCam qua OBS Virtual Camera & LSPosed Camera2
    ├── TASK-09_ui_control_and_sync_integration.md   # Điều khiển màn hình, xoay, cảm ứng & nối AndroidSyncControl
    └── TASK-10_full_antidetect_qa_and_shopee_verify.md # Kiểm thử tổng thể CPU-Z, RootBeer, Play Integrity & Shopee
```

---

## 2. Lộ Trình Thực Thi (Dependency Graph)

```text
TASK-01 (Host PC & AVD)
   └──> TASK-02 (KernelSU + SUSFS)
           ├──> TASK-03 (NoEmulator & cpufreq fix 0 MHz)
           ├──> TASK-04 (Host GPU & GL Renderer Spoof)
           └──> TASK-05 (KeyMint / TEE / Play Store)
                   └──> TASK-06 (Chipset Profile Manager)
                           ├──> TASK-07 (Sensor & Battery Daemon)
                           ├──> TASK-08 (Virtual Camera / VCam)
                           └──> TASK-09 (UI Control & Sync Integration)
                                   └──> TASK-10 (Full QA & Shopee Verification)
```

---

## 3. Danh Sách Repository Cần Clone Trong Toàn Dự Án
- **KernelSU + SUSFS:** `WildKernels/GKI_KernelSU_SUSFS`, `sidex15/susfs4ksu-module`, `ahmed-alnassif/ReSuSFS`
- **Ẩn Emulator (x86_64 AVD):** `ymuuuu/NoEmulator`
- **Tùy chọn Linux/KVM nâng cao:** `google/android-cuttlefish`, `REDROID/KernelSU_setup`
- **KeyMint / TEE / Play Integrity:** TrickyStore + Zygisk Next + PlayIntegrityFix (chi tiết ở `TASK-05`)

