cmake_minimum_required(VERSION 3.20)
project(YomoriTaskLogWorker LANGUAGES CXX)

if(NOT WIN32 OR NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
  message(FATAL_ERROR "Yomori.TaskLogWorker requires 64-bit Windows")
endif()

set(TARGET Yomori.TaskLogWorker)
add_executable(${TARGET} main.cpp)
target_compile_features(${TARGET} PRIVATE cxx_std_17)

set_target_properties(${TARGET} PROPERTIES
  OUTPUT_NAME "Yomori.TaskLogWorker"
  DEBUG_POSTFIX ""
  PREFIX ""
  CXX_STANDARD 17
  CXX_STANDARD_REQUIRED ON
  CXX_EXTENSIONS OFF
)

if(MSVC)
  target_compile_options(${TARGET} PRIVATE /W4 /permissive- /utf-8)
  set_property(TARGET ${TARGET} PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
endif()

target_compile_definitions(${TARGET} PRIVATE
  UNICODE
  _UNICODE
  _WIN32_WINNT=0x0A00
  WINVER=0x0A00
  NOMINMAX
  WIN32_LEAN_AND_MEAN
)

target_link_libraries(${TARGET} PRIVATE kernel32)
