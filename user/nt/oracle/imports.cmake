if(CMAKE_CROSSCOMPILING AND CMAKE_C_COMPILER_ID STREQUAL "GNU")
  # CMake's RC link rule omits -shared, even for resource-only forwarder DLLs.
  add_link_options("$<$<AND:$<STREQUAL:$<TARGET_PROPERTY:TYPE>,MODULE_LIBRARY>,$<LINK_LANGUAGE:RC>>:-shared>")

  # Link the upstream UCRT imports after the application targets are defined.
  function(oracle_link_imports)
    cmake_policy(SET CMP0079 NEW)
    target_link_libraries(telnet libucrtbase)
    target_link_libraries(shellbtrfs libucrtbase)
  endfunction()
  cmake_language(DEFER CALL oracle_link_imports)
endif()
