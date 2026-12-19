#pragma once
/* This embedding builds ReactOS RTL sources with their release diagnostics. */
#ifndef NDEBUG
#error Debug RTL requires a debugger binding
#endif
#define DPRINT(...) ((void)0)
#define DPRINT1(...) ((void)0)
