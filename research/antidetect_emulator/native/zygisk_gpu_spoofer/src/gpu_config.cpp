#include "gpu_config.hpp"

#include <android/log.h>
#include <atomic>
#include <cstdlib>
#include <fstream>
#include <mutex>
#include <sstream>

#define LOG_TAG "AntiDetectGPU"
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, LOG_TAG, __VA_ARGS__)

namespace antidetect {

static MobileGpuConfig g_cfg;
static std::atomic<bool> g_loaded{false};
static std::mutex g_cfg_mutex;

static std::string extract_json_string(const std::string& json, const std::string& key) {
    const std::string needle = "\"" + key + "\"";
    auto pos = json.find(needle);
    if (pos == std::string::npos) return {};
    pos = json.find(':', pos + needle.size());
    if (pos == std::string::npos) return {};
    pos = json.find('"', pos);
    if (pos == std::string::npos) return {};
    auto end = json.find('"', pos + 1);
    if (end == std::string::npos) return {};
    return json.substr(pos + 1, end - pos - 1);
}

static uint32_t extract_json_uint(const std::string& json, const std::string& key) {
    const std::string needle = "\"" + key + "\"";
    auto pos = json.find(needle);
    if (pos == std::string::npos) return 0;
    pos = json.find(':', pos + needle.size());
    if (pos == std::string::npos) return 0;
    while (pos + 1 < json.size() && (json[pos + 1] == ' ' || json[pos + 1] == '\t')) ++pos;
    return static_cast<uint32_t>(std::strtoul(json.c_str() + pos + 1, nullptr, 10));
}

bool load_runtime_config(const char* path) {
    std::lock_guard<std::mutex> lock(g_cfg_mutex);
    std::ifstream ifs(path);
    if (!ifs.is_open()) return false;
    std::stringstream ss;
    ss << ifs.rdbuf();
    const std::string body = ss.str();

    g_cfg.gl_vendor = extract_json_string(body, "gl_vendor");
    g_cfg.gl_renderer = extract_json_string(body, "gl_renderer");
    g_cfg.gl_version = extract_json_string(body, "gl_version");
    g_cfg.glsl_version = extract_json_string(body, "glsl_version");
    g_cfg.vulkan_device_name = extract_json_string(body, "vulkan_device_name");
    g_cfg.vulkan_vendor_id = extract_json_uint(body, "vulkan_vendor_id");
    g_cfg.vulkan_device_id = extract_json_uint(body, "vulkan_device_id");
    g_cfg.vulkan_device_type = extract_json_uint(body, "vulkan_device_type");

    const bool ok = !g_cfg.gl_renderer.empty();
    g_loaded.store(ok, std::memory_order_release);
    if (ok) {
        LOGI("Loaded Guest Mobile GPU profile: %s / %s (Vulkan vendor=0x%X)",
             g_cfg.gl_vendor.c_str(), g_cfg.gl_renderer.c_str(), g_cfg.vulkan_vendor_id);
    }
    return ok;
}

bool is_config_loaded() {
    return g_loaded.load(std::memory_order_acquire);
}

const MobileGpuConfig& get_gpu_config() {
    return g_cfg;
}

}  // namespace antidetect

