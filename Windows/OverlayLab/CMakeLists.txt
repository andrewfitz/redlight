cmake_minimum_required(VERSION 3.20)
project(RedlightOverlayLab LANGUAGES CXX)

add_executable(redlight-overlay-lab main.cpp)
target_compile_features(redlight-overlay-lab PRIVATE cxx_std_17)
if(WIN32)
    target_sources(redlight-overlay-lab PRIVATE windows.cpp)
    target_compile_definitions(redlight-overlay-lab PRIVATE WIN32_LEAN_AND_MEAN NOMINMAX _WIN32_WINNT=0x0A00)
    target_link_libraries(redlight-overlay-lab PRIVATE user32 gdi32)
endif()

if(MINGW)
    target_link_options(redlight-overlay-lab PRIVATE -static)
endif()

include(CTest)
if(BUILD_TESTING)
    add_executable(overlay-math-tests math-tests.cpp)
    target_compile_features(overlay-math-tests PRIVATE cxx_std_17)
    if(MINGW)
        target_link_options(overlay-math-tests PRIVATE -static)
    endif()
    add_test(NAME overlay-math COMMAND overlay-math-tests)
    add_test(NAME overlay-prediction COMMAND "${CMAKE_COMMAND}"
        "-DPROBE=$<TARGET_FILE:redlight-overlay-lab>"
        "-DRAMP=${CMAKE_CURRENT_SOURCE_DIR}/../Fixtures/generated/late.ramp"
        -P "${CMAKE_CURRENT_SOURCE_DIR}/prediction-tests.cmake")
endif()
