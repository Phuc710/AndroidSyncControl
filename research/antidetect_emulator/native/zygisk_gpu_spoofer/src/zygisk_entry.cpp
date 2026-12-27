#include "gpu_config.hpp"
#include "gpu_hooks.hpp"

extern "C" __attribute__((visibility("default")))
bool antidetect_gpu_init(const char* config_path) {
    return antidetect::load_runtime_config(config_path ? config_path : "/data/local/tmp/antidetect_gpu.json");
}

extern "C" __attribute__((visibility("default")))
void antidetect_gpu_register_originals(void* orig_gl, void* orig_vk) {
    antidetect::set_orig_gl_get_string(orig_gl);
    antidetect::set_orig_vk_get_properties(orig_vk);
}

extern "C" __attribute__((visibility("default")))
void antidetect_gpu_register_originals_v2(void* orig_gl, void* orig_egl, void* orig_vk, void* orig_vk2) {
    antidetect::set_orig_gl_get_string(orig_gl);
    antidetect::set_orig_egl_query_string(orig_egl);
    antidetect::set_orig_vk_get_properties(orig_vk);
    antidetect::set_orig_vk_get_properties2(orig_vk2);
}

__attribute__((constructor))
static void on_library_load() {
    antidetect::load_runtime_config();
}

