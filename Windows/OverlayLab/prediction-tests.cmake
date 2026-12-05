function(check_prediction expected)
    execute_process(COMMAND "${PROBE}" predict ${ARGN}
        RESULT_VARIABLE status OUTPUT_VARIABLE output ERROR_VARIABLE error)
    if(NOT "${status}" STREQUAL "0" OR NOT output MATCHES "${expected}([\r\n]|$)")
        message(FATAL_ERROR "Prediction failed (${status}): ${error}\n${output}")
    endif()
endfunction()

function(check_bad_fixture file)
    execute_process(COMMAND "${PROBE}" predict 0 0 0 0 "${file}"
        RESULT_VARIABLE status OUTPUT_VARIABLE output ERROR_VARIABLE error)
    if(NOT "${status}" STREQUAL "2" OR NOT output STREQUAL ""
        OR NOT error MATCHES "1536-byte little-endian RGB LUT fixture")
        message(FATAL_ERROR "Accepted invalid fixture (${status}): ${error}\n${output}")
    endif()
endfunction()

check_prediction("black,0,0,0,0,0,77,0,0,19789,0,0" 179 109 0 0)
check_prediction("white,1,3,255,255,255,255,255,255,19824,0,0" 0 0 0 0 "${RAMP}")

string(REPEAT "a" 1535 short_contents)
file(WRITE "overlay-short-fixture.ramp" "${short_contents}")
file(WRITE "overlay-long-fixture.ramp" "${short_contents}aa")
check_bad_fixture("overlay-short-fixture.ramp")
check_bad_fixture("overlay-long-fixture.ramp")
