#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <wincrypt.h>
#include "host.h"

extern const struct Host *host;
#define CHECK(condition) do { if (!(condition)) host->fail(__LINE__, #condition); } while (0)
#define FAILS(call, error) do { host->setError(0); CHECK(!(call)); CHECK(host->getError() == (DWORD)(error)); } while (0)

#if !GUEST
void run(void); // consumer.c
#endif
