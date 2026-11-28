cmake_minimum_required(VERSION 3.21)
project(trackpadcore LANGUAGES C)

add_library(trackpadcore SHARED trackpad.c)
target_compile_definitions(trackpadcore PRIVATE TP_EXPORTS)
target_compile_features(trackpadcore PUBLIC c_std_11)
if(WIN32)
    target_sources(trackpadcore PRIVATE capture_windows.c)
    target_link_libraries(trackpadcore PRIVATE user32 setupapi cfgmgr32)
endif()

add_executable(trackpadcore-tests test_trackpad.c trackpad.c)
target_compile_features(trackpadcore-tests PRIVATE c_std_11)

foreach(target trackpadcore trackpadcore-tests)
    if(MSVC)
        target_compile_options(${target} PRIVATE /W4 /WX)
    else()
        target_compile_options(${target} PRIVATE -Wall -Wextra -Werror -pedantic)
    endif()
endforeach()

enable_testing()
add_test(NAME trackpadcore COMMAND trackpadcore-tests)
