#include "audiohd_dsp.h"
#include <string.h>

int main(void) {
    if (audiohd_abi_version() != 1 || audiohd_create(48000, 0, "competitive-fps") != NULL ||
        audiohd_create(48000, 2, "invalid") != NULL) return 1;
    audiohd_handle* dsp = audiohd_create(48000, 2, "competitive-fps");
    if (!dsp) return 2;
    float input[148] = {0.123f, -0.0f, 0.5f, -1.0f}, output[148];
    const int result = audiohd_latency_frames(dsp) == 72 &&
        audiohd_set_param(dsp, AUDIOHD_BYPASS, 1.0f) == 0 &&
        audiohd_process(dsp, input, output, 74) == 0 &&
        memcmp(input, output + 144, 4 * sizeof(float)) == 0;
    audiohd_destroy(dsp);
    return result ? 0 : 3;
}
