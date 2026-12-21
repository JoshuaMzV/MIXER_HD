include(FetchContent)
if(POLICY CMP0135)
    cmake_policy(SET CMP0135 NEW)
endif()

set(AUDIOHD_F2_DEPS "${PROJECT_SOURCE_DIR}/third_party/cache" CACHE PATH "Caché local de archivos de dependencias")

function(audiohd_dependency name archive url hash)
    if(EXISTS "${AUDIOHD_F2_DEPS}/${archive}")
        set(url "${AUDIOHD_F2_DEPS}/${archive}")
    endif()
    FetchContent_Declare(${name} URL "${url}" URL_HASH "SHA256=${hash}")
    FetchContent_MakeAvailable(${name})
    set(${name}_SOURCE_DIR "${${name}_SOURCE_DIR}" PARENT_SCOPE)
endfunction()

audiohd_dependency(rnnoise rnnoise-v0.2.tar.gz
    "https://codeload.github.com/xiph/rnnoise/tar.gz/refs/tags/v0.2"
    E4A17EB1493B7551F9F7781D2ACC67B8847D6ED7C4B64DB0FD62C017021AE1EC)
audiohd_dependency(rnnoise_weights model.tar.gz
    "https://media.xiph.org/rnnoise/models/rnnoise_data-0b50c45.tar.gz"
    4AC81C5C0884EC4BD5907026AAAE16209B7B76CD9D7F71AF582094A2F98F4B43)
audiohd_dependency(apm apm.zip
    "https://github.com/Sqhh99/webrtc-audio-processing/releases/download/m155.8059.4.0/webrtc-audio-processing.windows_x86_64.zip"
    FD726EED6FAB2BED563A05C132361D3308175F5D1B73E28B5B14DF8434B10777)

set(apm "${apm_SOURCE_DIR}")
set(apm_dll "${apm}/bin/webrtc-audio-processing-3-1.dll")
set(rn "${rnnoise_SOURCE_DIR}/src")
set(weights "${rnnoise_weights_SOURCE_DIR}/src")
option(AUDIOHD_RNNOISE_FULL_MODEL "Usar el modelo completo de RNNoise 0.2" OFF)
if(AUDIOHD_RNNOISE_FULL_MODEL)
    set(model "${weights}/rnnoise_data.c")
    set(model_headers "${weights}")
else()
    set(model "${weights}/rnnoise_data_little.c")
    set(model_headers "${CMAKE_CURRENT_BINARY_DIR}/rnnoise-model")
    configure_file("${weights}/rnnoise_data_little.h" "${model_headers}/rnnoise_data.h" COPYONLY)
endif()

add_library(audiohd_rnnoise STATIC
    "${rn}/celt_lpc.c" "${rn}/denoise.c" "${rn}/kiss_fft.c" "${rn}/nnet.c"
    "${rn}/nnet_default.c" "${rn}/parse_lpcnet_weights.c" "${rn}/pitch.c"
    "${rn}/rnn.c" "${rn}/rnnoise_tables.c" "${model}"
    "${rn}/x86/x86_dnn_map.c" "${rn}/x86/x86cpu.c"
    "${rn}/x86/nnet_sse4_1.c" "${rn}/x86/nnet_avx2.c")
target_include_directories(audiohd_rnnoise PUBLIC "${rnnoise_SOURCE_DIR}/include" PRIVATE "${rn}" "${model_headers}" "${weights}")
# Igual que configure de Xiph: en producción se usan los pesos cuantizados cuando están disponibles.
target_compile_definitions(audiohd_rnnoise PRIVATE RNNOISE_BUILD _USE_MATH_DEFINES RNN_ENABLE_X86_RTCD __SSE2__ DISABLE_DEBUG_FLOAT)
# Conserva el despacho de Xiph para no ejecutar instrucciones AVX2 en la ruta base.
set_source_files_properties("${rn}/x86/nnet_sse4_1.c" PROPERTIES COMPILE_DEFINITIONS "__SSE4_1__")
set_source_files_properties("${rn}/x86/nnet_avx2.c" PROPERTIES
    COMPILE_OPTIONS "/arch:AVX2" COMPILE_DEFINITIONS "__FMA__")
target_compile_options(audiohd_rnnoise PRIVATE $<$<CONFIG:Release>:/O2> $<$<CONFIG:Release>:/fp:fast>)

add_library(audiohd_webrtc SHARED IMPORTED GLOBAL)
set_target_properties(audiohd_webrtc PROPERTIES IMPORTED_LOCATION "${apm_dll}"
    IMPORTED_IMPLIB "${apm}/lib/webrtc-audio-processing-3.lib"
    INTERFACE_INCLUDE_DIRECTORIES "${apm}/include/webrtc-audio-processing-3;${apm}/include")
target_compile_definitions(audiohd_webrtc INTERFACE WEBRTC_WIN WEBRTC_ENABLE_SYMBOL_EXPORT NOMINMAX)

add_library(audiohd_mic STATIC mic_pipeline.cpp)
target_include_directories(audiohd_mic PUBLIC "${CMAKE_CURRENT_SOURCE_DIR}")
target_compile_options(audiohd_mic PRIVATE /utf-8 /W4)
target_link_libraries(audiohd_mic PUBLIC audiohd_rnnoise PRIVATE AudioHD.Dsp audiohd_webrtc)

add_executable(AudioHD.Engine main.cpp wasapi.cpp)
target_include_directories(AudioHD.Engine PRIVATE ../third_party)
target_compile_definitions(AudioHD.Engine PRIVATE NOMINMAX WIN32_LEAN_AND_MEAN)
target_compile_options(AudioHD.Engine PRIVATE /utf-8 /W4)
target_link_libraries(AudioHD.Engine PRIVATE audiohd_mic audiohd_presets ole32 avrt uuid)
set_target_properties(AudioHD.Engine PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}")
add_custom_command(TARGET AudioHD.Engine POST_BUILD COMMAND ${CMAKE_COMMAND} -E copy_if_different
    "${apm_dll}" "$<TARGET_FILE_DIR:AudioHD.Engine>")
set(_f5_df_dll "${CMAKE_SOURCE_DIR}/build-f5/deps/dfn/target/release/df.dll")
set(_f5_df_model "${CMAKE_SOURCE_DIR}/build-f5/deps/dfn/models/DeepFilterNet3_onnx.tar.gz")
if(EXISTS "${_f5_df_dll}" AND EXISTS "${_f5_df_model}")
    add_custom_command(TARGET AudioHD.Engine POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E copy_if_different "${_f5_df_dll}" "$<TARGET_FILE_DIR:AudioHD.Engine>"
        COMMAND ${CMAKE_COMMAND} -E copy_if_different "${_f5_df_model}" "$<TARGET_FILE_DIR:AudioHD.Engine>")
endif()

if(BUILD_TESTING)
    add_executable(audiohd_mic_tests ../tests/mic_engine_tests.cpp ../tests/allocation_hook.cpp)
    target_compile_options(audiohd_mic_tests PRIVATE /utf-8)
    target_compile_definitions(audiohd_mic_tests PRIVATE DOCTEST_CONFIG_USE_STD_HEADERS NOMINMAX WIN32_LEAN_AND_MEAN)
    target_include_directories(audiohd_mic_tests PRIVATE ../third_party)
    target_link_libraries(audiohd_mic_tests PRIVATE audiohd_mic AudioHD.Dsp audiohd_presets)
    set_target_properties(audiohd_mic_tests PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}")
    add_custom_command(TARGET audiohd_mic_tests POST_BUILD COMMAND ${CMAKE_COMMAND} -E copy_if_different
        "${apm_dll}" "$<TARGET_FILE_DIR:audiohd_mic_tests>")
    add_test(NAME audiohd_mic_engine COMMAND audiohd_mic_tests)
    set_tests_properties(audiohd_mic_engine PROPERTIES RUN_SERIAL TRUE)
    add_executable(wsola_splice_probe ../tests/probes/wsola_splice_probe.cpp)
    target_include_directories(wsola_splice_probe PRIVATE .)
    target_compile_options(wsola_splice_probe PRIVATE /utf-8)
    set_target_properties(wsola_splice_probe PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}")
    add_test(NAME wsola_splice_probe COMMAND wsola_splice_probe)
    set(AUDIOHD_VOICE_FIXTURE "" CACHE FILEPATH "Muestra WAV de voz limpia para probar voz + ventilador + teclado")
    if(AUDIOHD_VOICE_FIXTURE)
        if(NOT Python3_Interpreter_FOUND OR NOT EXISTS "${AUDIOHD_VOICE_FIXTURE}")
            message(FATAL_ERROR "La prueba de voz de F2 requiere Python y un AUDIOHD_VOICE_FIXTURE válido.")
        endif()
        add_test(NAME audiohd_mic_noise_fixture COMMAND "${Python3_EXECUTABLE}"
            "${CMAKE_CURRENT_SOURCE_DIR}/../tests/mic_fixture.py" "$<TARGET_FILE:AudioHD.Engine>"
            "${CMAKE_BINARY_DIR}/mic-fixture" --voice "${AUDIOHD_VOICE_FIXTURE}")
    endif()
endif()

if(audiohd_ipo)
    # Mantiene las instrucciones especializadas detrás del despacho de CPU de Xiph.
    set_property(SOURCE "${rn}/x86/nnet_sse4_1.c" "${rn}/x86/nnet_avx2.c"
        APPEND PROPERTY COMPILE_OPTIONS $<$<CONFIG:Release>:/GL->)
    set_property(TARGET audiohd_rnnoise PROPERTY INTERPROCEDURAL_OPTIMIZATION_RELEASE TRUE)
    set_property(TARGET audiohd_mic AudioHD.Engine PROPERTY INTERPROCEDURAL_OPTIMIZATION_RELEASE TRUE)
    if(BUILD_TESTING)
        set_property(TARGET audiohd_mic_tests PROPERTY INTERPROCEDURAL_OPTIMIZATION_RELEASE TRUE)
    endif()
endif()
