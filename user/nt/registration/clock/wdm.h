/* Only the hosted targets see this header. The hardware alias is not mapped
 * in a component. Kernel clock fields reside in its private launch page. */
#include_next <wdm.h>
#undef KI_USER_SHARED_DATA
#define KI_USER_SHARED_DATA 0x8000e01000ULL
