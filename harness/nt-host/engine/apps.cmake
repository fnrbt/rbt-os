# The default window uses Shell32 drag registration, Comdlg32 file titles,
# and the Comctl32 status bar. Keep these providers eager.
set_image_base(notepad 0x8002a00000)

# Clipboard Viewer only needs the HTML Help control for Help Topics.
set_image_base(clipbrd 0x8002900000)
rbt_delay_imports(clipbrd hhctrl.ocx)

# Defer the print dialogs' spooler and Shcore's COM helpers. Neither is
# used to initialize the Notepad window or these DLLs.
rbt_delay_imports(comdlg32 winspool.drv)
rbt_delay_imports(shcore combase)

get_target_property(dialog_sources comdlg32 SOURCES)
list(FILTER dialog_sources EXCLUDE REGEX "(^|/)filedlg(31)?[.]c$")
set_property(TARGET comdlg32 PROPERTY SOURCES "${dialog_sources}")
target_sources(comdlg32 PRIVATE "${port}/filedlg.c" "${port}/filedlg31.c")
target_include_directories(comdlg32 PRIVATE "${REACTOS_SOURCE_DIR}/dll/win32/comdlg32")
