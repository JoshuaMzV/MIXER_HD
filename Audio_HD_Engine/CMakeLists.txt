cmake_minimum_required(VERSION 3.22)
project(AudioHD.Engine VERSION 1.0.0 LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
if(NOT CMAKE_SIZEOF_VOID_P EQUAL 8 OR NOT CMAKE_SYSTEM_PROCESSOR MATCHES "^(AMD64|amd64|x86_64|X86_64)$")
    message(FATAL_ERROR "F1 requiere x64")
endif()
option(AUDIOHD_ENABLE_AVX2 "Compilar también el backend AVX2" ON)

add_library(AudioHD.Dsp STATIC
    dsp/src/filters.cpp dsp/src/dynamics.cpp dsp/src/limiter.cpp dsp/src/chain.cpp)
target_include_directories(AudioHD.Dsp PUBLIC dsp/include)
set_target_properties(AudioHD.Dsp PROPERTIES POSITION_INDEPENDENT_CODE ON)
if(MSVC)
    target_compile_options(AudioHD.Dsp PRIVATE /W4 /utf-8 $<$<CONFIG:Release>:/O2>)
else()
    target_compile_options(AudioHD.Dsp PRIVATE -Wall -Wextra -Wpedantic)
endif()
if(AUDIOHD_ENABLE_AVX2)
    # Objeto separado para mantener AVX2 fuera de la optimización intermodular del código base.
    add_library(audiohd_peak_avx2 OBJECT dsp/src/peak_avx2.cpp)
    set_target_properties(audiohd_peak_avx2 PROPERTIES POSITION_INDEPENDENT_CODE ON
                          INTERPROCEDURAL_OPTIMIZATION_RELEASE OFF)
    target_sources(AudioHD.Dsp PRIVATE $<TARGET_OBJECTS:audiohd_peak_avx2>)
    target_compile_definitions(AudioHD.Dsp PRIVATE AUDIOHD_HAS_AVX2)
    if(MSVC)
        target_compile_options(audiohd_peak_avx2 PRIVATE /W4 /utf-8 /arch:AVX2 $<$<CONFIG:Release>:/O2>)
    else()
        target_compile_options(audiohd_peak_avx2 PRIVATE -Wall -Wextra -Wpedantic -mavx2)
    endif()
endif()

file(READ "presets/reference.json" REFERENCE_PRESETS)
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS presets/reference.json)
configure_file(cli/presets.inc.in generated/presets.inc @ONLY)
add_library(audiohd_presets STATIC cli/presets.cpp)
target_link_libraries(audiohd_presets PUBLIC AudioHD.Dsp)
target_include_directories(audiohd_presets PUBLIC cli PRIVATE third_party "${CMAKE_CURRENT_BINARY_DIR}/generated")
set_target_properties(audiohd_presets PROPERTIES POSITION_INDEPENDENT_CODE ON)

add_library(audiohd_dsp SHARED capi/audiohd_dsp.cpp)
target_compile_definitions(audiohd_dsp PRIVATE AUDIOHD_DLL)
target_include_directories(audiohd_dsp PUBLIC capi)
target_link_libraries(audiohd_dsp PRIVATE audiohd_presets)

add_executable(audiohd_cli cli/main.cpp)
target_link_libraries(audiohd_cli PRIVATE audiohd_presets)
target_include_directories(audiohd_cli PRIVATE third_party)

add_executable(audiohd_bench bench/main.cpp)
target_link_libraries(audiohd_bench PRIVATE audiohd_presets)
target_include_directories(audiohd_bench PRIVATE tests)

if(MSVC)
    foreach(target audiohd_presets audiohd_dsp audiohd_cli audiohd_bench)
        target_compile_options(${target} PRIVATE /utf-8)
    endforeach()
endif()
target_include_directories(audiohd_bench PRIVATE third_party)
target_compile_definitions(audiohd_bench PRIVATE
    AUDIOHD_BENCH_BASELINE="${CMAKE_CURRENT_SOURCE_DIR}/bench/baseline.json")

# MSVC puede fusionar etapas escalares entre unidades de traducción. El backend
# AVX2 queda fuera de LTCG para conservar la frontera de instrucciones.
if(MSVC)
    include(CheckIPOSupported)
    check_ipo_supported(RESULT audiohd_ipo LANGUAGES CXX)
    if(audiohd_ipo)
        set_property(TARGET AudioHD.Dsp audiohd_cli audiohd_dsp audiohd_bench
                     PROPERTY INTERPROCEDURAL_OPTIMIZATION_RELEASE TRUE)
    endif()
endif()

include(CTest)
if(BUILD_TESTING)
    add_executable(audiohd_tests tests/dsp_tests.cpp tests/allocation_hook.cpp)
    target_include_directories(audiohd_tests PRIVATE third_party dsp/src)
    target_compile_definitions(audiohd_tests PRIVATE DOCTEST_CONFIG_USE_STD_HEADERS)
    target_link_libraries(audiohd_tests PRIVATE audiohd_presets)
    if(MSVC)
        target_compile_options(audiohd_tests PRIVATE /utf-8)
    endif()
    add_test(NAME audiohd_dsp_tests COMMAND audiohd_tests)
    add_test(NAME audiohd_gamechain_regression COMMAND audiohd_bench --regression)
    add_test(NAME audiohd_gamechain_sse2_regression COMMAND audiohd_bench --sse2 --regression)
    set_tests_properties(audiohd_gamechain_regression audiohd_gamechain_sse2_regression PROPERTIES RUN_SERIAL TRUE)
    add_executable(audiohd_capi_test tests/capi_test.c)
    target_link_libraries(audiohd_capi_test PRIVATE audiohd_dsp)
    add_test(NAME audiohd_c_abi COMMAND audiohd_capi_test)
    find_package(Python3 COMPONENTS Interpreter QUIET)
    if(Python3_Interpreter_FOUND)
        add_test(NAME audiohd_wav_cli COMMAND "${Python3_EXECUTABLE}"
            "${CMAKE_CURRENT_SOURCE_DIR}/tests/cli_test.py" "$<TARGET_FILE:audiohd_cli>")
    else()
        message(WARNING "Python 3 no encontrado: cli_test.py no se registró. Define Python3_EXECUTABLE para habilitar la prueba WAV.")
    endif()
endif()

option(AUDIOHD_BUILD_ENGINE "Construir el host WASAPI de F2 (Windows/MSVC)" OFF)
if(AUDIOHD_BUILD_ENGINE)
    if(NOT WIN32 OR NOT MSVC)
        message(FATAL_ERROR "F2 requiere Windows con MSVC x64")
    endif()
    add_subdirectory(engine)
    target_compile_definitions(audiohd_bench PRIVATE AUDIOHD_BENCH_MIC)
    target_link_libraries(audiohd_bench PRIVATE audiohd_mic)
    add_custom_command(TARGET audiohd_bench POST_BUILD COMMAND ${CMAKE_COMMAND} -E copy_if_different
        "$<TARGET_FILE:audiohd_webrtc>" "$<TARGET_FILE_DIR:audiohd_bench>")
    if(BUILD_TESTING)
        add_test(NAME audiohd_micchain_40x COMMAND audiohd_bench --mic)
        set_tests_properties(audiohd_micchain_40x PROPERTIES RUN_SERIAL TRUE)
    endif()
endif()

option(AUDIOHD_ENABLE_F5_PROTO "Banco offline F5 proto (libDF + Steam Audio)" OFF)
if(AUDIOHD_ENABLE_F5_PROTO)
    set(F5_DEPS "${CMAKE_CURRENT_SOURCE_DIR}/build-f5/deps")
    target_sources(audiohd_bench PRIVATE bench/f5_proto.cpp bench/f5_thread.cpp tests/allocation_hook.cpp)
    target_include_directories(audiohd_bench PRIVATE
        "${CMAKE_CURRENT_SOURCE_DIR}/engine"
        "${F5_DEPS}/steamaudio/steamaudio/include"
        "${F5_DEPS}/onnxruntime/build/native/include")
    target_link_libraries(audiohd_bench PRIVATE
        audiohd_rnnoise
        "${F5_DEPS}/steamaudio/steamaudio/lib/windows-x64/phonon.lib"
        "${F5_DEPS}/onnxruntime/runtimes/win-x64/native/onnxruntime.lib")
    target_compile_definitions(audiohd_bench PRIVATE
        AUDIOHD_BENCH_F5_PROTO
        AUDIOHD_F5_FIXTURE_WAV="${CMAKE_CURRENT_SOURCE_DIR}/build-f3/mic-fixture/entrada.wav"
        AUDIOHD_F5_CLEAN_WAV="${CMAKE_CURRENT_SOURCE_DIR}/tests/fixtures/f5_clean_voice.wav"
        AUDIOHD_F5_FIXTURES_DIR="${CMAKE_CURRENT_SOURCE_DIR}/tests/fixtures"
        AUDIOHD_F5_ORT_DIR="${F5_DEPS}/dfn/models/dfn3_onnx"
        AUDIOHD_F5_MODEL_DEF="${F5_DEPS}/dfn/models/DeepFilterNet3_onnx.tar.gz"
        AUDIOHD_F5_MODEL_LL="${F5_DEPS}/dfn/models/DeepFilterNet3_ll_onnx.tar.gz")
    add_custom_command(TARGET audiohd_bench POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E copy_if_different
            "${F5_DEPS}/steamaudio/steamaudio/lib/windows-x64/phonon.dll"
            "$<TARGET_FILE_DIR:audiohd_bench>"
        COMMAND ${CMAKE_COMMAND} -E copy_if_different
            "${F5_DEPS}/dfn/target/release/df.dll"
            "$<TARGET_FILE_DIR:audiohd_bench>"
        COMMAND ${CMAKE_COMMAND} -E copy_if_different
            "${F5_DEPS}/onnxruntime/runtimes/win-x64/native/onnxruntime.dll"
            "$<TARGET_FILE_DIR:audiohd_bench>"
        COMMAND ${CMAKE_COMMAND} -E copy_if_different
            "${F5_DEPS}/onnxruntime/runtimes/win-x64/native/onnxruntime_providers_shared.dll"
            "$<TARGET_FILE_DIR:audiohd_bench>")
endif()
