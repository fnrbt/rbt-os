include("${CMAKE_CURRENT_LIST_DIR}/delay.cmake")

# Use the upstream targets, imports, linker and library selection. All
# generated processor-specific sources live in the private output tree.
function(rbt_units)
    if(NOT TARGET ntoskrnl)
        return()
    endif()
    set(port "${CMAKE_CURRENT_FUNCTION_LIST_DIR}")
    # build.sh passes all seven on every configure, so the cache cannot go
    # stale. An external program runs only in the desktop split, and the
    # desktop split runs nothing else.
    option(RBT_NT_EXTERNAL "Launch the external program described by the boot volume's rbtlaunch.bin" OFF)
    option(RBT_NT_TCP "Register the TCP provider described by catalog.h" OFF)
    option(RBT_NT_XAUDIO2_7 "Register the trusted XAudio2 2.7 DLL's COM classes" OFF)
    option(RBT_NT_DOMAIN_PROOF "Tests only: also launch the program described by rbtpeer.bin" OFF)
    foreach(flag IN ITEMS RBT_NT_SPLIT RBT_NT_DESKTOP_SPLIT RBT_NT_ASYNC)
        if(NOT "${${flag}}" MATCHES "^[01]$")
            message(FATAL_ERROR "${flag} must be 0 or 1, not '${${flag}}'")
        endif()
    endforeach()
    if(RBT_NT_DESKTOP_SPLIT AND NOT RBT_NT_SPLIT)
        message(FATAL_ERROR "RBT_NT_DESKTOP_SPLIT=1 requires RBT_NT_SPLIT=1")
    endif()
    if(RBT_NT_ASYNC AND NOT RBT_NT_DESKTOP_SPLIT)
        message(FATAL_ERROR "RBT_NT_ASYNC=1 requires RBT_NT_DESKTOP_SPLIT=1")
    endif()
    if(RBT_NT_EXTERNAL AND NOT RBT_NT_DESKTOP_SPLIT)
        message(FATAL_ERROR "RBT_NT_EXTERNAL requires RBT_NT_DESKTOP_SPLIT=1")
    endif()
    if(RBT_NT_DESKTOP_SPLIT AND NOT RBT_NT_EXTERNAL)
        message(FATAL_ERROR "RBT_NT_DESKTOP_SPLIT=1 requires RBT_NT_EXTERNAL")
    endif()
    if(RBT_NT_XAUDIO2_7 AND NOT RBT_NT_DESKTOP_SPLIT)
        message(FATAL_ERROR "RBT_NT_XAUDIO2_7 requires RBT_NT_DESKTOP_SPLIT=1")
    endif()
    # The checks above make RBT_NT_EXTERNAL imply the desktop split.
    if(RBT_NT_DOMAIN_PROOF AND NOT RBT_NT_EXTERNAL)
        message(FATAL_ERROR "RBT_NT_DOMAIN_PROOF requires RBT_NT_EXTERNAL")
    endif()
    if(RBT_NT_DOMAIN_PROOF AND (RBT_NT_TCP OR RBT_NT_XAUDIO2_7))
        message(FATAL_ERROR "RBT_NT_DOMAIN_PROOF conflicts with RBT_NT_TCP and RBT_NT_XAUDIO2_7")
    endif()
    foreach(t IN ITEMS ntoskrnl win32k rtl cmlib)
        target_include_directories(${t} BEFORE PRIVATE "${CMAKE_BINARY_DIR}/engine-clock")
    endforeach()
    get_target_property(files ntoskrnl SOURCES)
    # desktop_callback.sh generates these units only for the desktop split.
    set(split_units)
    if(RBT_NT_DESKTOP_SPLIT)
        set(split_units ke/amd64/usercall.c ke/amd64/except.c ps/kill.c)
    endif()
    foreach(unit IN ITEMS ke/amd64/ctxswitch.S ke/amd64/trap.S ke/amd64/usercall_asm.S
                          ke/amd64/thrdini.c ps/psmgr.c mm/section.c io/iomgr/iomgr.c io/iomgr/iofunc.c
                          ke/amd64/stubs.c mm/ARM3/procsup.c ex/work.c ps/process.c mm/ARM3/wslist.cpp
                          mm/ARM3/pagfault.c ke/amd64/traphandler.c
                          mm/ARM3/sysldr.c config/cmsysini.c config/cmdelay.c
                          mm/ARM3/section.c mm/ARM3/virtual.c mm/ARM3/vadnode.c mm/ARM3/session.c
                          ${split_units})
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
    if(RBT_NT_EXTERNAL)
        target_compile_definitions(rbtlogon PRIVATE RBT_NT_EXTERNAL=1)
        # boot.c's side of the pump rendezvous. The only other kernel unit
        # that sees this is rbtcap.c, in the desktop split block below.
        set_property(SOURCE "${port}/boot.c" TARGET_DIRECTORY ntoskrnl
            APPEND PROPERTY COMPILE_DEFINITIONS RBT_NT_EXTERNAL=1)
    endif()

    if(RBT_NT_DOMAIN_PROOF)
        target_compile_definitions(rbtlogon PRIVATE RBT_NT_DOMAIN_PROOF=1)
    endif()

    # Keep the stock Unicode CRT entry and complete resource scripts.
    set_image_base(winmine 0x8002600000)
    rbt_delay_imports(winmine shell32 winmm) # About and sound effects
    set_image_base(calc 0x8002800000)
    rbt_delay_imports(calc shell32) # About; common controls are needed at startup.
    include("${port}/apps.cmake")

    target_sources(ntoskrnl PRIVATE "${port}/input.c" "${port}/wave.c" "${port}/disk.c" "${port}/hive.c" "${port}/documents.c" "${port}/rbtcap.c")
    get_target_property(sources win32k SOURCES)
    list(FILTER sources EXCLUDE REGEX "(^|/)user/ntuser/(desktop|msgqueue|vis|windc|winpos|window)[.]c$")
    list(FILTER sources EXCLUDE REGEX "(^|/)gdi/ntgdi/dclife[.]c$")
    set_property(TARGET win32k PROPERTY SOURCES "${sources}")
    target_sources(win32k PRIVATE "${port}/desktop.c" "${port}/msgqueue.c"
                                    "${port}/vis.c" "${port}/windc.c" "${port}/winpos.c" "${port}/window.c"
                                    "${port}/dclife.c" "${port}/rootless.c")
    target_sources(win32k PRIVATE "${port}/video_probe.c")
    # Also from desktop_callback.sh. Only win32k's side of the batch changes.
    if(RBT_NT_DESKTOP_SPLIT)
        get_target_property(sources win32k SOURCES)
        set(batch "${sources}")
        list(FILTER batch INCLUDE REGEX "(^|/)gdi/ntgdi/gdibatch[.]c$")
        list(LENGTH batch count)
        if(NOT count EQUAL 1)
            message(FATAL_ERROR "Unexpected ReactOS target: need one gdi/ntgdi/gdibatch.c, not ${count}")
        endif()
        list(REMOVE_ITEM sources ${batch})
        set_property(TARGET win32k PROPERTY SOURCES "${sources}")
        target_sources(win32k PRIVATE "${port}/gdibatch.c")
    endif()
    target_sources(ntoskrnl PRIVATE "${port}/video.c" "${port}/video_settings.c" "${port}/volume.c")
    target_sources(ntoskrnl PRIVATE "${port}/boot.c" "${port}/pool.c" "${port}/loader.c" "${port}/registry.c"
                                     "${port}/projection.c" "${port}/proof.c" "${port}/rtlatom.c" "${port}/graphics.c"
                                     "${port}/client.c" "${port}/io.c" "${port}/stacks.c" "${port}/roots.c" "${port}/workers.c"
                                     "${port}/child.c" "${port}/nls.c" "${port}/parameters.c" "${port}/interrupts.c")
    set_property(SOURCE "${REACTOS_SOURCE_DIR}/ntoskrnl/mm/ARM3/expool.c" TARGET_DIRECTORY ntoskrnl
        APPEND PROPERTY COMPILE_DEFINITIONS MiAllocatePoolPages=RbtAllocatePoolPages MiFreePoolPages=RbtFreePoolPages)
    if(RBT_NT_TCP)
        set_property(SOURCE "${port}/registry.c" TARGET_DIRECTORY ntoskrnl
            APPEND PROPERTY COMPILE_DEFINITIONS RBT_NT_TCP=1)
    endif()
    if(RBT_NT_XAUDIO2_7)
        set_property(SOURCE "${port}/registry.c" TARGET_DIRECTORY ntoskrnl
            APPEND PROPERTY COMPILE_DEFINITIONS RBT_NT_XAUDIO2_7=1)
    endif()
    # The isolated executive. Only boot.c sees the definition, so changing
    # profile in this shared output tree does not rebuild the kernel.
    if(RBT_NT_SPLIT)
        target_sources(ntoskrnl PRIVATE "${port}/split.c")
        set_property(SOURCE "${port}/boot.c" TARGET_DIRECTORY ntoskrnl
            APPEND PROPERTY COMPILE_DEFINITIONS RBT_NT_SPLIT=1)
        if(RBT_NT_DESKTOP_SPLIT)
            set_property(SOURCE "${port}/split.c" "${port}/roots.c" TARGET_DIRECTORY ntoskrnl
                APPEND PROPERTY COMPILE_DEFINITIONS RBT_NT_DESKTOP_SPLIT=1)
            # Named objects: object_scope.sh compiles the policy, and
            # split_policy.inc supplies OB's reference to a root directory.
            set_property(SOURCE "${port}/NtObjectScope.obj" TARGET_DIRECTORY ntoskrnl
                PROPERTY EXTERNAL_OBJECT TRUE)
            target_sources(ntoskrnl PRIVATE "${port}/NtObjectScope.obj")
            set_property(SOURCE "${REACTOS_SOURCE_DIR}/ntoskrnl/ob/obname.c" TARGET_DIRECTORY ntoskrnl
                APPEND PROPERTY COMPILE_DEFINITIONS ObReferenceObjectByHandle=RbtReferenceObjectRoot)
            # boot.c samples the clock for the ring while the client is quiescent.
            if(RBT_NT_ASYNC)
                set_property(SOURCE "${port}/split.c" "${port}/boot.c" TARGET_DIRECTORY ntoskrnl
                    APPEND PROPERTY COMPILE_DEFINITIONS RBT_NT_ASYNC=1)
            endif()
            # Read from the environment; build.sh configures on every build.
            if("$ENV{RBT_NT_SPLIT_TRACE}" STREQUAL "1")
                set_property(SOURCE "${port}/split.c" TARGET_DIRECTORY ntoskrnl
                    APPEND PROPERTY COMPILE_DEFINITIONS RBT_NT_SPLIT_TRACE=1)
            endif()
            set_property(SOURCE "${port}/rbtcap.c" TARGET_DIRECTORY ntoskrnl
                APPEND PROPERTY COMPILE_DEFINITIONS RBT_NT_EXTERNAL=1)
        endif()
    endif()
endfunction()
cmake_language(DEFER CALL rbt_units)
