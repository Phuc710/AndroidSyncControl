#include "extension_filter.hpp"
#include "gpu_config.hpp"
#include "gpu_hooks.hpp"

#include <dlfcn.h>
#include <mutex>
#include <string>

namespace antidetect {

constexpr int32_t EGL_VENDOR_ENUM = 0x3053;
constexpr int32_t EGL_EXTENSIONS_ENUM = 0x3055;

using eglQueryString_t = const char* (*)(void*, int32_t);
static eglQueryString_t g_orig_eglQueryString = nullptr;
static std::mutex g_egl_ext_mutex;
static std::string g_filtered_egl_exts;

void set_orig_egl_query_string(void* fn) {
    if (fn) g_orig_eglQueryString = reinterpret_cast<eglQueryString_t>(fn);
}

}  // namespace antidetect

extern "C" __attribute__((visibility("default")))
const char* hooked_eglQueryString(void* dpy, int32_t name) {
    using namespace antidetect;
    if (!g_orig_eglQueryString) {
        g_orig_eglQueryString = reinterpret_cast<eglQueryString_t>(dlsym(RTLD_NEXT, "eglQueryString"));
    }
    if (is_config_loaded()) {
        const auto& cfg = get_gpu_config();
        if (name == EGL_VENDOR_ENUM && !cfg.gl_vendor.empty()) {
            return cfg.gl_vendor.c_str();
        }
        if (name == EGL_EXTENSIONS_ENUM && g_orig_eglQueryString) {
            const char* raw = g_orig_eglQueryString(dpy, name);
            std::lock_guard<std::mutex> lock(g_egl_ext_mutex);
            g_filtered_egl_exts = sanitize_extension_list(raw);
            return g_filtered_egl_exts.c_str();
        }
    }
    return g_orig_eglQueryString ? g_orig_eglQueryString(dpy, name) : nullptr;
}

