# The default window uses Shell32 drag registration, Comdlg32 file titles,
# and the Comctl32 status bar. Keep these providers eager.
set_image_base(notepad 0x8002a00000)

# Defer the print dialogs' spooler and Shcore's COM helpers. Neither is
# used to initialize the Notepad window or these DLLs.
rbt_delay_imports(comdlg32 winspool.drv)
rbt_delay_imports(shcore combase)
