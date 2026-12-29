# The desktop split's client images are stock except for these delayed imports, one
# corrected expression in kernel32's create.c and, if the package asks for "private"
# dialogs, comdlg32's two file dialog units.
# CMAKE_PROJECT_INCLUDE runs after every project() call; act only on the root
# ReactOS project, and wait until all of its targets exist.

# CreateFileW reports STATUS_FILE_IS_A_DIRECTORY as ERROR_PATH_NOT_FOUND if the path
# ends in a backslash, and otherwise as ERROR_ACCESS_DENIED. The stock test accepts
# any last character, so every path takes the first branch. Compile a corrected copy
# from the build tree, in the stock unit's place and with the target's own flags.
function(rbt_fix_create_file)
    set(unit client/file/create.c)
    get_target_property(source_dir kernel32 SOURCE_DIR)
    get_target_property(binary_dir kernel32 BINARY_DIR)
    set(stock "${source_dir}/${unit}")
    set(fixed "${binary_dir}/${unit}")

    file(SHA256 "${stock}" hash)
    if(NOT hash STREQUAL "559d9b2ad2d9257ff0a32b6ed8bb3bd74da47ba0c8c097d19bf4a42a42b508e4")
        message(FATAL_ERROR "Unexpected ReactOS source: ${stock} has SHA-256 ${hash}")
    endif()
    file(READ "${stock}" text)
    set(old [=[NtPathU.Buffer[NtPathU.Length / sizeof(WCHAR) - 1])]=])
    set(new [=[NtPathU.Buffer[NtPathU.Length / sizeof(WCHAR) - 1] == L'\\')]=])
    string(FIND "${text}" "${old}" first)
    string(FIND "${text}" "${old}" last REVERSE)
    if(first EQUAL -1 OR NOT first EQUAL last)
        message(FATAL_ERROR "Unexpected ReactOS source: need exactly one '${old}' in ${stock}")
    endif()
    string(REPLACE "${old}" "${new}" text "${text}")

    # Leave an identical copy alone, so that configuring again rebuilds nothing.
    set(previous "")
    if(EXISTS "${fixed}")
        file(READ "${fixed}" previous)
    endif()
    if(NOT "x${previous}" STREQUAL "x${text}")
        file(WRITE "${fixed}" "${text}")
    endif()
    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${stock}")

    get_target_property(sources kernel32 SOURCES)
    set(matches "${sources}")
    list(FILTER matches INCLUDE REGEX "(^|/)client/file/create[.]c$")
    list(LENGTH matches count)
    if(NOT count EQUAL 1)
        message(FATAL_ERROR "Unexpected ReactOS target: need one ${unit} in kernel32, not '${matches}'")
    endif()
    # Keep the unit's position, and so the link order.
    list(FIND sources "${matches}" index)
    list(INSERT sources ${index} "${fixed}")
    list(REMOVE_ITEM sources "${matches}")
    set_property(TARGET kernel32 PROPERTY SOURCES "${sources}")
    target_include_directories(kernel32 PRIVATE "${source_dir}")
endfunction()

if(PROJECT_NAME STREQUAL "REACTOS" AND CMAKE_CURRENT_SOURCE_DIR STREQUAL CMAKE_SOURCE_DIR)
    # build.sh passes this on every configure, empty for the stock dialogs, so
    # an earlier build's choice cannot survive in the cache.
    if(NOT DEFINED RBT_NT_PRIVATE_DIALOGS)
        message(FATAL_ERROR "RBT_NT_PRIVATE_DIALOGS must be a directory, or empty for the stock dialogs")
    endif()
    include("${CMAKE_CURRENT_LIST_DIR}/delay.cmake")
    cmake_language(DEFER CALL rbt_delay_desktop_imports)
    cmake_language(DEFER CALL rbt_fix_create_file)
    if(NOT RBT_NT_PRIVATE_DIALOGS STREQUAL "")
        foreach(unit IN ITEMS filedlg.c filedlg31.c)
            if(NOT IS_ABSOLUTE "${RBT_NT_PRIVATE_DIALOGS}" OR NOT EXISTS "${RBT_NT_PRIVATE_DIALOGS}/${unit}")
                message(FATAL_ERROR "RBT_NT_PRIVATE_DIALOGS: need an absolute directory with ${unit}, not '${RBT_NT_PRIVATE_DIALOGS}'")
            endif()
        endforeach()
        cmake_language(DEFER CALL rbt_private_dialogs "${RBT_NT_PRIVATE_DIALOGS}")
    endif()
endif()
