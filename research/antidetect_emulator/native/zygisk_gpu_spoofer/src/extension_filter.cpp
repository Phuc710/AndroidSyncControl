#include "extension_filter.hpp"

#include <sstream>

namespace antidetect {

bool is_desktop_or_emu_extension(const std::string& token) {
    static const char* const kBlockedPrefixes[] = {
        "GL_ANGLE_", "EGL_ANGLE_",
        "GL_NV_", "EGL_NV_", "GL_NVX_",
        "GL_AMD_", "EGL_AMD_", "GL_ATI_",
        "GL_INTEL_", "GL_MESA_", "EGL_MESA_",
        "GL_CHROMIUM_", "EGL_CHROMIUM_",
        "GL_GOOGLE_", "EGL_GOOGLE_",
    };
    for (const char* prefix : kBlockedPrefixes) {
        if (token.rfind(prefix, 0) == 0) return true;
    }
    return false;
}

std::string sanitize_extension_list(const char* raw) {
    if (!raw || !*raw) return {};
    std::istringstream iss(raw);
    std::ostringstream oss;
    std::string tok;
    bool first = true;
    while (iss >> tok) {
        if (is_desktop_or_emu_extension(tok)) continue;
        if (!first) oss << ' ';
        oss << tok;
        first = false;
    }
    return oss.str();
}

}  // namespace antidetect

