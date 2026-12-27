#pragma once

#include <string>

namespace antidetect {

bool is_desktop_or_emu_extension(const std::string& token);
std::string sanitize_extension_list(const char* raw);

}  // namespace antidetect

