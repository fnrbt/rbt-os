#include <stdint.h>

/* The two callback numbers come from the same list as USER32's full table. */
#define DEFINE_USER32_CALLBACK(id, value, fn) id = value,
enum {
#include <u32cb.h>
};
#undef DEFINE_USER32_CALLBACK

typedef int32_t (*Callback)(void *, uint32_t);
extern int32_t User32CallSendAsyncProcForKernel(void *, uint32_t);
extern int32_t User32DeliverUserAPC(void *, uint32_t);

static const Callback callbacks[] = {
    [USER32_CALLBACK_SENDASYNCPROC] = User32CallSendAsyncProcForKernel,
    [USER32_CALLBACK_DELIVERUSERAPC] = User32DeliverUserAPC,
};

struct Request {
    uint32_t api_number;
    uint32_t argument_length;
    uint32_t buffer_offset;
};

extern void EnterCallback(uint32_t api, const Callback *table);

/* The transport consumes NtCallbackReturn and retires this one-shot child.
 * A return here can only complete via the bridge as a failed launch. */
int CallbackClient(unsigned argument)
{
    const volatile struct Request *request = (const volatile struct Request *)UINT64_C(0x8000030000);
    uint32_t api;
    if (argument == 1)
        api = USER32_CALLBACK_DELIVERUSERAPC;
    else if (argument == 2)
        api = USER32_CALLBACK_SENDASYNCPROC;
    else
        return 201;

    if (request->api_number != api || request->argument_length != 0 || request->buffer_offset != 0x58)
        return 202;

    EnterCallback(api, callbacks);
    return 203;
}
