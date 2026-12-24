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

# Use the upstream targets, imports, linker and library selection. All
# generated processor-specific sources live in the private output tree.
function(rbt_units)
    if(NOT TARGET ntoskrnl)
        return()
    endif()
    set(port "${CMAKE_CURRENT_FUNCTION_LIST_DIR}")
    foreach(t IN ITEMS ntoskrnl win32k rtl cmlib)
        target_include_directories(${t} BEFORE PRIVATE "${CMAKE_BINARY_DIR}/engine-clock")
    endforeach()
    get_target_property(files ntoskrnl SOURCES)
    foreach(unit IN ITEMS ke/amd64/ctxswitch.S ke/amd64/trap.S ke/amd64/usercall_asm.S
                          ke/amd64/thrdini.c ps/psmgr.c mm/section.c io/iomgr/iomgr.c
                          ke/amd64/stubs.c mm/ARM3/procsup.c ex/work.c ps/process.c mm/ARM3/wslist.cpp
                          mm/ARM3/pagfault.c ke/amd64/traphandler.c
                          mm/ARM3/sysldr.c config/cmsysini.c config/cmdelay.c
                          mm/ARM3/section.c mm/ARM3/virtual.c mm/ARM3/vadnode.c mm/ARM3/session.c)
        list(FIND files "${REACTOS_SOURCE_DIR}/ntoskrnl/${unit}" index)
        if(index EQUAL -1)
            list(FIND files "${unit}" index)
        endif()
        if(index EQUAL -1)
            message(FATAL_ERROR "Unexpected ReactOS target: missing ${unit}")
        endif()
        get_filename_component(name "${unit}" NAME)
        if(unit STREQUAL "mm/ARM3/section.c")
            set(name armsection.c)
        endif()
        list(REMOVE_AT files ${index})
        list(INSERT files ${index} "${port}/${name}")
    endforeach()
    set_property(TARGET ntoskrnl PROPERTY SOURCES "${files}")
    # Reuse SMSS's native entry, port loop, subsystem registration and
    # session implementation. Replace only startup policy in this build.
    get_target_property(sources smss SOURCES)
    foreach(unit IN ITEMS smss.c sminit.c)
        list(FIND sources "${REACTOS_SOURCE_DIR}/base/system/smss/${unit}" index)
        if(index EQUAL -1)
            list(FIND sources "${unit}" index)
        endif()
        if(index EQUAL -1)
            message(FATAL_ERROR "Missing SMSS source ${unit}")
        endif()
        list(REMOVE_AT sources ${index})
        list(INSERT sources ${index} "${port}/${unit}")
    endforeach()
    set_property(TARGET smss PROPERTY SOURCES "${sources}")
    target_include_directories(smss PRIVATE "${REACTOS_SOURCE_DIR}/base/system/smss")
    add_executable(rbtlogon "${port}/logon.c")
    set_module_type(rbtlogon win32gui ENTRYPOINT DesktopMain IMAGEBASE 0x8002300000)
    add_importlibs(rbtlogon user32 gdi32 kernel32 ntdll)

    # Keep the stock Unicode CRT entry and complete resource scripts.
    set_image_base(winmine 0x8002600000)
    rbt_delay_imports(winmine shell32 winmm) # About and sound effects
    set_image_base(calc 0x8002800000)
    rbt_delay_imports(calc shell32) # About; common controls are needed at startup.
    include("${port}/apps.cmake")

    target_sources(ntoskrnl PRIVATE "${port}/input.c" "${port}/disk.c" "${port}/hive.c" "${port}/documents.c" "${port}/rbtcap.c")
    get_target_property(sources win32k SOURCES)
    list(FILTER sources EXCLUDE REGEX "(^|/)user/ntuser/(desktop|msgqueue|vis|windc|winpos|window)[.]c$")
    list(FILTER sources EXCLUDE REGEX "(^|/)gdi/ntgdi/dclife[.]c$")
    set_property(TARGET win32k PROPERTY SOURCES "${sources}")
    target_sources(win32k PRIVATE "${port}/desktop.c" "${port}/msgqueue.c"
                                    "${port}/vis.c" "${port}/windc.c" "${port}/winpos.c" "${port}/window.c"
                                    "${port}/dclife.c" "${port}/rootless.c")
    target_sources(win32k PRIVATE "${port}/video_probe.c")
    target_sources(ntoskrnl PRIVATE "${port}/video.c" "${port}/video_settings.c" "${port}/volume.c")
    target_sources(ntoskrnl PRIVATE "${port}/boot.c" "${port}/pool.c" "${port}/loader.c" "${port}/registry.c"
                                     "${port}/projection.c" "${port}/proof.c" "${port}/rtlatom.c" "${port}/graphics.c"
                                     "${port}/client.c" "${port}/io.c" "${port}/stacks.c" "${port}/roots.c" "${port}/workers.c"
                                     "${port}/child.c" "${port}/nls.c" "${port}/parameters.c" "${port}/interrupts.c")
    set_property(SOURCE "${REACTOS_SOURCE_DIR}/ntoskrnl/mm/ARM3/expool.c" TARGET_DIRECTORY ntoskrnl
        APPEND PROPERTY COMPILE_DEFINITIONS MiAllocatePoolPages=RbtAllocatePoolPages MiFreePoolPages=RbtFreePoolPages)
endfunction()
cmake_language(DEFER CALL rbt_units)
