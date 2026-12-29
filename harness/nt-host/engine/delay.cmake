# Shared by platform.cmake (the engine tree) and client.cmake (the desktop
# split's stock client tree), so both load comdlg32 and shcore the same way and
# take the classic file dialogs from the same generated sources.

# Keep the upstream import libraries and delay-load helper, but do not
# require feature-only DLLs when the NT loader starts the application.
function(rbt_delay_imports module)
    get_target_property(imports ${module} LINK_LIBRARIES)
    foreach(provider IN LISTS ARGN)
        get_filename_component(name "${provider}" NAME_WE)
        list(REMOVE_ITEM imports "lib${name}")
    endforeach()
    set_property(TARGET ${module} PROPERTY LINK_LIBRARIES "${imports}")
    add_delay_importlibs(${module} ${ARGN})
endfunction()

# Defer the print dialogs' spooler and Shcore's COM helpers. Neither is
# used to initialize the Notepad window or these DLLs.
function(rbt_delay_desktop_imports)
    rbt_delay_imports(comdlg32 winspool.drv)
    rbt_delay_imports(shcore combase)
endfunction()

# Replace comdlg32's two file dialog units with those that dialogs.sh generated
# in the absolute directory dir. Each tree still compiles them with its own flags.
function(rbt_private_dialogs dir)
    get_target_property(sources comdlg32 SOURCES)
    set(stock "${sources}")
    list(FILTER stock INCLUDE REGEX "(^|/)filedlg(31)?[.]c$")
    list(LENGTH stock count)
    if(NOT count EQUAL 2)
        message(FATAL_ERROR "Unexpected ReactOS target: need filedlg.c and filedlg31.c in comdlg32, not '${stock}'")
    endif()
    list(REMOVE_ITEM sources ${stock})
    set_property(TARGET comdlg32 PROPERTY SOURCES "${sources}")
    target_sources(comdlg32 PRIVATE "${dir}/filedlg.c" "${dir}/filedlg31.c")
    target_include_directories(comdlg32 PRIVATE "${REACTOS_SOURCE_DIR}/dll/win32/comdlg32")
endfunction()
