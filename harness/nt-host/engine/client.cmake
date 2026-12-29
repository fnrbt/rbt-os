# The desktop split's client images are stock except for these delayed imports and,
# if the package asks for "private" dialogs, comdlg32's two file dialog units.
# CMAKE_PROJECT_INCLUDE runs after every project() call; act only on the root
# ReactOS project, and wait until all of its targets exist.
if(PROJECT_NAME STREQUAL "REACTOS" AND CMAKE_CURRENT_SOURCE_DIR STREQUAL CMAKE_SOURCE_DIR)
    # build.sh passes this on every configure, empty for the stock dialogs, so
    # an earlier build's choice cannot survive in the cache.
    if(NOT DEFINED RBT_NT_PRIVATE_DIALOGS)
        message(FATAL_ERROR "RBT_NT_PRIVATE_DIALOGS must be a directory, or empty for the stock dialogs")
    endif()
    include("${CMAKE_CURRENT_LIST_DIR}/delay.cmake")
    cmake_language(DEFER CALL rbt_delay_desktop_imports)
    if(NOT RBT_NT_PRIVATE_DIALOGS STREQUAL "")
        foreach(unit IN ITEMS filedlg.c filedlg31.c)
            if(NOT IS_ABSOLUTE "${RBT_NT_PRIVATE_DIALOGS}" OR NOT EXISTS "${RBT_NT_PRIVATE_DIALOGS}/${unit}")
                message(FATAL_ERROR "RBT_NT_PRIVATE_DIALOGS: need an absolute directory with ${unit}, not '${RBT_NT_PRIVATE_DIALOGS}'")
            endif()
        endforeach()
        cmake_language(DEFER CALL rbt_private_dialogs "${RBT_NT_PRIVATE_DIALOGS}")
    endif()
endif()
