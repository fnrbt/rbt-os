#pragma once
#define HOST_NATIVE_PROCESS
#include <intrin.h>
unsigned long long processor_read(unsigned long offset);
#define __readgsqword processor_read
#include "../combined/platform.h"

void report(unsigned word);
void rendezvous(void);
void start_native(void *heap, unsigned bytes, unsigned identity);
void launch_process(PEPROCESS process, PETHREAD thread, void *heap, unsigned bytes, unsigned identity);
void enter_user(void);
