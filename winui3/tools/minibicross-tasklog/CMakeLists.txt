set(TARGET minibicross-tasklog)
add_library(${TARGET} SHARED minibicross_tasklog.cpp)
target_link_libraries(${TARGET} PRIVATE llama ggml Threads::Threads)
target_compile_features(${TARGET} PRIVATE cxx_std_17)
set_target_properties(${TARGET} PROPERTIES PREFIX "")

if (LLAMA_TOOLS_INSTALL)
    install(TARGETS ${TARGET} RUNTIME LIBRARY)
endif()
