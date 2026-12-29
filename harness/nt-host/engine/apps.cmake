# The default window uses Shell32 drag registration, Comdlg32 file titles,
# and the Comctl32 status bar. Keep these providers eager.
set_image_base(notepad 0x8002a00000)

# Regedit calls OleInitialize before even parsing command-line options.
# Keep the normal OLE imports and the stock application sources.
set_image_base(regedit 0x8003f00000)

# Clipboard Viewer only needs the HTML Help control for Help Topics.
set_image_base(clipbrd 0x8002900000)
rbt_delay_imports(clipbrd hhctrl.ocx)

# Comdlg32 and Shcore: delay.cmake shares these with the split's client tree.
rbt_delay_desktop_imports()

if(RBT_CAPDLLS)
    get_target_property(dialog_sources comdlg32 SOURCES)
    # The stock dialogs stay linked; capdialogs.c exports the file pickers.
    list(FILTER dialog_sources EXCLUDE REGEX "(^|/)filedlg[.]c$")
    set_property(TARGET comdlg32 PROPERTY SOURCES "${dialog_sources}")
    target_sources(comdlg32 PRIVATE "${port}/capfiledlg.c" "${port}/capdialogs.c")
    target_include_directories(comdlg32 PRIVATE "${REACTOS_SOURCE_DIR}/dll/win32/comdlg32")

    # user/nt/dlls/build.sh writes this import library before Ninja starts.
    set(rbtcap_implib "${CMAKE_BINARY_DIR}/librbtcap.a")
    target_link_libraries(comdlg32 "${rbtcap_implib}")

    add_executable(captest "${port}/captest.c")
    set_module_type(captest win32gui ENTRYPOINT CapMain IMAGEBASE 0x8003d80000)
    target_link_libraries(captest "${rbtcap_implib}")
    add_importlibs(captest comdlg32 user32 kernel32 ntdll)

    # Only these kernel units test the option. A target-wide definition would
    # rebuild all of ntoskrnl when a shared cache switches profiles.
    set_property(SOURCE "${port}/rbtcap.c" "${port}/nls.c" TARGET_DIRECTORY ntoskrnl
        APPEND PROPERTY COMPILE_DEFINITIONS RBT_CAPDLLS=1)
    target_compile_definitions(rbtlogon PRIVATE RBT_CAPDLLS=1)
else()
    rbt_private_dialogs("${port}")
endif()
