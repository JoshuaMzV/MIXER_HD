#pragma once
#include <stddef.h>
#include <stdint.h>

#ifdef _WIN32
# ifdef AUDIOHD_DLL
#  define AUDIOHD_API __declspec(dllexport)
# else
#  define AUDIOHD_API __declspec(dllimport)
# endif
#else
# define AUDIOHD_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct audiohd_handle audiohd_handle;

enum audiohd_param {
    AUDIOHD_BYPASS = 1,
    AUDIOHD_TRIM_DB = 2,
    AUDIOHD_FOOTSTEPS = 3
};

// ABI v1. El llamador serializa set_param/process y conserva la propiedad de los búferes.
// latency_frames se aplica también en bypass. Los búferes pueden coincidir para procesar in-place.
AUDIOHD_API uint32_t audiohd_abi_version(void);
AUDIOHD_API audiohd_handle* audiohd_create(uint32_t rate, uint32_t channels, const char* preset);
AUDIOHD_API uint32_t audiohd_latency_frames(const audiohd_handle* handle);
AUDIOHD_API int audiohd_set_param(audiohd_handle* handle, enum audiohd_param parameter, float value);
AUDIOHD_API int audiohd_process(audiohd_handle* handle, const float* in, float* out, size_t frames);
AUDIOHD_API void audiohd_destroy(audiohd_handle* handle);

#ifdef __cplusplus
}
#endif
