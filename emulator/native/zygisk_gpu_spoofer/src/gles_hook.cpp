#include "extension_filter.hpp"
#include "gpu_config.hpp"
#include "gpu_hooks.hpp"

#include <dlfcn.h>
#include <mutex>
#include <string>

namespace antidetect {

constexpr uint32_t GL_VENDOR_ENUM = 0x1F00;
constexpr uint32_t GL_RENDERER_ENUM = 0x1F01;
constexpr uint32_t GL_VERSION_ENUM = 0x1F02;
constexpr uint32_t GL_EXTENSIONS_ENUM = 0x1F03;
constexpr uint32_t GL_SHADING_LANGUAGE_VERSION_ENUM = 0x8B8C;

using glGetString_t = const unsigned char* (*)(uint32_t);
static glGetString_t g_orig_glGetString = nullptr;
static std::mutex g_ext_mutex;
static std::string g_filtered_gl_exts;

void set_orig_gl_get_string(void* fn) {
    if (fn) g_orig_glGetString = reinterpret_cast<glGetString_t>(fn);
}

}  // namespace antidetect

extern "C" __attribute__((visibility("default")))
const unsigned char* hooked_glGetString(uint32_t name) {
    using namespace antidetect;
    if (!g_orig_glGetString) {
        g_orig_glGetString = reinterpret_cast<glGetString_t>(dlsym(RTLD_NEXT, "glGetString"));
    }
    if (is_config_loaded()) {
        const auto& cfg = get_gpu_config();
        if (name == GL_VENDOR_ENUM && !cfg.gl_vendor.empty())
            return reinterpret_cast<const unsigned char*>(cfg.gl_vendor.c_str());
        if (name == GL_RENDERER_ENUM && !cfg.gl_renderer.empty())
            return reinterpret_cast<const unsigned char*>(cfg.gl_renderer.c_str());
        if (name == GL_VERSION_ENUM && !cfg.gl_version.empty())
            return reinterpret_cast<const unsigned char*>(cfg.gl_version.c_str());
        if (name == GL_SHADING_LANGUAGE_VERSION_ENUM && !cfg.glsl_version.empty())
            return reinterpret_cast<const unsigned char*>(cfg.glsl_version.c_str());
        if (name == GL_EXTENSIONS_ENUM && g_orig_glGetString) {
            const auto* raw = reinterpret_cast<const char*>(g_orig_glGetString(name));
            std::lock_guard<std::mutex> lock(g_ext_mutex);
            g_filtered_gl_exts = sanitize_extension_list(raw);
            return reinterpret_cast<const unsigned char*>(g_filtered_gl_exts.c_str());
        }
    }
    return g_orig_glGetString ? g_orig_glGetString(name) : nullptr;
}

