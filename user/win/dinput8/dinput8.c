// COM objects and USER32 glue for Dinput8.fs, which implements all input state.
//
// Keys, buttons and the wheel come only from messages that the cooperative window's own thread
// removes from its queue while that window is in the foreground with the focus and, for a
// mouse, the capture. Mouse motion comes from \\.\RbtMouse, which the compositor grants to the
// foreground window. The limits that follow from this:
// - DISCL_FOREGROUND | DISCL_NONEXCLUSIVE is the only cooperative level.
// - The window's thread must pump messages, and it alone can acquire. Any thread may read.
// - A mouse cannot be acquired without \\.\RbtMouse. Cursor positions never replace it.
// - Motion is fetched, and timestamped, by Poll, GetDeviceState and GetDeviceData. Motion alone
//   does not signal the notification event until one of these fetches it.
// - A key held since before Acquire shows up with its next autorepeat; a button does not.
#define CONST_VTABLE
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#define DIRECTINPUT_VERSION 0x0800
#include <windows.h>
#include <dinput.h>
#include <stddef.h>
#include <stdint.h>

// Losing the foreground or focus leaves a device Unacquired, as Unacquire does, and keeps its
// unread events. Any other loss makes it Lost, which is reported once and drops them.
enum { Unacquired, Acquired, Lost };
enum { MaxEvents = 4096 };

// \\.\RbtMouse requests, all METHOD_BUFFERED
enum {
    MouseGrant = 0x222080,   // In: the HWND, as 8 bytes
    MousePoll = 0x222084,    // Out: LONG[2], the device's motion since the last poll
    MouseRelease = 0x222088,
};

// Dinput8.fs relies on this layout.
struct Input {
    int64_t phase, mouse, size, capacity;
    DIDEVICEOBJECTDATA *events;
    int64_t head, count, overflow;
    BYTE image[256];
    UINT_PTR *appData; // By object offset. NULL until the application sets one.
};
#define AT(type, field, at) _Static_assert(offsetof(type, field) == (at), #type "." #field)
AT(struct Input, size, 16);
AT(struct Input, events, 32);
AT(struct Input, head, 40);
AT(struct Input, overflow, 56);
AT(struct Input, image, 64);
AT(struct Input, appData, 320);
AT(DIDEVICEOBJECTDATA, dwTimeStamp, 8);
AT(DIDEVICEOBJECTDATA, uAppData, 16);
AT(DIMOUSESTATE2, lZ, 8);
AT(DIMOUSESTATE2, rgbButtons, 12);
_Static_assert(sizeof(struct Input) == 328 && sizeof(DIDEVICEOBJECTDATA) == 24, "input layouts");
_Static_assert(sizeof(UINT_PTR) == 8 && sizeof(DIPROPPOINTER) == 24, "application data layouts");
_Static_assert(sizeof(DIMOUSESTATE) == 16 && sizeof(DIMOUSESTATE2) == 20, "mouse layouts");

int32_t DinputEnter(int64_t, int64_t);
int32_t DinputFlush(int64_t);
int32_t DinputStatus(int64_t);
int32_t DinputMessage(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t DinputMotion(int64_t, int64_t, int64_t, int64_t, int64_t);
int32_t DinputState(int64_t, int64_t, int64_t);
int32_t DinputData(int64_t, int64_t, int64_t, int64_t);

#define P(pointer) ((int64_t)(uintptr_t)(pointer))
#define U(value) ((int64_t)(uint32_t)(value))

// The A and W interfaces of an object differ only in the strings they take, so they share
// methods and a vtable. Each is one face of the object: 0 for A, 1 for W.
struct Face { const void *methods; void *owner; };
struct Factory { struct Face faces[2]; LONG refs; };

struct Device {
    struct Face faces[2];
    LONG refs;
    struct Device *next;
    struct Input input;
    DWORD bufferSize;        // As requested. The ring has at most MaxEvents entries.
    HANDLE event;
    HWND window;
    DWORD thread;            // The window's
    BOOL attached;           // Has hooks. Only the window's thread sets or clears this.
    BOOL captured;           // This library set the capture and has to release it.
    HHOOK messages, calls;   // Shared by all attached devices of a thread
};

// The lock guards everything below and all device fields. It is never held while calling
// anything that may run application code.
static CRITICAL_SECTION lock;
static struct Device *devices;
static DWORD sequence;
// The granted \\.\RbtMouse, or NULL. All acquired mice share it, since they can only be on the
// one foreground window. It is open exactly while there is such a mouse.
static HANDLE rawMouse;

static void clear(void *at, size_t size)
{
    for (BYTE *to = at; size; --size) *to++ = 0;
}

static BOOL same(const GUID *a, const GUID *b)
{
    const BYTE *x = (const BYTE *)a, *y = (const BYTE *)b;
    for (size_t i = 0; i < sizeof *a; ++i)
        if (x[i] != y[i]) return FALSE;
    return TRUE;
}

static void *allocate(size_t size) { return HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, size); }
static void release(void *memory) { if (memory) HeapFree(GetProcessHeap(), 0, memory); }

static void setFaces(struct Face *faces, const void *methods, void *owner)
{
    faces[0] = faces[1] = (struct Face){methods, owner};
}

static HRESULT query(struct Face *faces, REFIID iid, REFIID ansi, REFIID wide, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (!iid) return E_POINTER;
    if (same(iid, wide)) *out = &faces[1];
    else if (same(iid, ansi) || same(iid, &IID_IUnknown)) *out = &faces[0];
    else return E_NOINTERFACE;
    IUnknown *object = *out;
    object->lpVtbl->AddRef(object);
    return S_OK;
}

// --- acquisition --------------------------------------------------------------

static void destroy(struct Device *device)
{
    release(device->input.events);
    release(device->input.appData);
    release(device);
}

static void unlink(struct Device *device)
{
    struct Device **link = &devices;
    while (*link != device) link = &(*link)->next;
    *link = device->next;
}

// The phase that the window's present situation allows: Acquired if it has all that an
// acquisition needs. Focus and capture belong to its thread, so another thread can only see the
// foreground. Losing the focus usually takes the capture along, so the focus decides first.
static int standing(const struct Device *device)
{
    const HWND window = device->window;
    if (!IsWindow(window)) return Lost;
    if (GetForegroundWindow() != window) return Unacquired;
    if (GetCurrentThreadId() != device->thread) return Acquired;
    if (GetFocus() != window) return Unacquired;
    return device->input.mouse && GetCapture() != window ? Lost : Acquired;
}

static void closeMouse(HANDLE mouse)
{
    DWORD bytes = 0;
    DeviceIoControl(mouse, MouseRelease, NULL, 0, NULL, 0, &bytes, NULL);
    CloseHandle(mouse);
}

// Call after ending any acquisition, or failing to begin one.
static void closeUnusedMouse(void)
{
    if (!rawMouse) return;
    for (const struct Device *device = devices; device; device = device->next)
        if (device->input.mouse && device->input.phase == Acquired) return;
    closeMouse(rawMouse);
    rawMouse = NULL;
}

// End an acquisition that the application did not end, as Unacquired or Lost.
static void lose(struct Device *device, int phase)
{
    DinputEnter(P(&device->input), phase);
    closeUnusedMouse();
    if (device->event) SetEvent(device->event);
}

static BOOL readMotion(HANDLE mouse, LONG *motion)
{
    const DWORD size = 2 * sizeof *motion;
    DWORD bytes = 0;
    return DeviceIoControl(mouse, MousePoll, NULL, 0, motion, size, &bytes, NULL) && bytes == size;
}

// Give the motion since the last fetch to every acquired mouse. If the grant is gone, they are
// all lost.
static void fetchMotion(void)
{
    if (!rawMouse) return;
    LONG motion[2] = {0, 0};
    const BOOL valid = readMotion(rawMouse, motion);
    const DWORD time = GetTickCount();
    BOOL changed = FALSE;
    for (struct Device *device = devices; device; device = device->next) {
        if (!device->input.mouse || device->input.phase != Acquired) continue;
        if (!valid) lose(device, Lost);
        else if (DinputMotion(P(&device->input), motion[0], motion[1], U(time), U(sequence + 1))) {
            changed = TRUE;
            if (device->event) SetEvent(device->event);
        }
    }
    if (changed) ++sequence;
}

// Have the mouse granted to a window, with no earlier motion pending.
static BOOL openMouse(HWND window)
{
    fetchMotion(); // What is pending belongs to the mice that are already acquired.
    if (rawMouse) return TRUE;
    const HANDLE mouse = CreateFileW(L"\\\\.\\RbtMouse", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                     NULL, OPEN_EXISTING, 0, NULL);
    if (mouse == INVALID_HANDLE_VALUE) return FALSE;
    uint64_t target = (uint64_t)(uintptr_t)window;
    DWORD bytes = 0;
    LONG stale[2];
    if (!DeviceIoControl(mouse, MouseGrant, &target, sizeof target, NULL, 0, &bytes, NULL) || !readMotion(mouse, stale)) {
        closeMouse(mouse);
        return FALSE;
    }
    rawMouse = mouse;
    return TRUE;
}

static void observe(void)
{
    for (struct Device *device = devices; device; device = device->next) {
        if (device->input.phase != Acquired) continue;
        const int phase = standing(device);
        if (phase != Acquired) lose(device, phase);
    }
}

// Give back the hooks and capture of this thread's devices that are no longer acquired, and
// free those that are also released. Call without the lock.
static void settle(void)
{
    const DWORD thread = GetCurrentThreadId();
    for (;;) {
        EnterCriticalSection(&lock);
        struct Device *device = devices;
        while (device && !(device->attached && device->thread == thread && device->input.phase != Acquired))
            device = device->next;
        if (!device) {
            LeaveCriticalSection(&lock);
            return;
        }
        BOOL hooksUsed = FALSE;
        struct Device *heir = NULL;
        for (struct Device *other = devices; other; other = other->next) {
            if (other == device || !other->attached || other->thread != thread) continue;
            hooksUsed = TRUE;
            if (other->input.mouse && other->input.phase == Acquired && other->window == device->window) heir = other;
        }
        BOOL captured = device->captured;
        if (captured && heir) {
            heir->captured = TRUE;
            captured = FALSE;
        }
        const HWND window = device->window;
        const HHOOK messages = device->messages, calls = device->calls;
        const BOOL unused = !device->refs;
        device->attached = device->captured = FALSE;
        device->messages = device->calls = NULL;
        if (unused) unlink(device);
        LeaveCriticalSection(&lock);

        if (!hooksUsed && messages) UnhookWindowsHookEx(messages);
        if (!hooksUsed && calls) UnhookWindowsHookEx(calls);
        if (captured && GetCapture() == window) ReleaseCapture();
        if (unused) destroy(device);
    }
}

// Notice a loss before acting on a device.
static void watch(void)
{
    EnterCriticalSection(&lock);
    observe();
    LeaveCriticalSection(&lock);
    settle();
}

// Bracket a read of a device: notice a loss, and bring a mouse up to date.
static void beginRead(const struct Device *device)
{
    EnterCriticalSection(&lock);
    observe();
    if (device->input.mouse && device->input.phase == Acquired) fetchMotion();
}

static void endRead(void)
{
    LeaveCriticalSection(&lock);
    settle();
}

// After ending an acquisition: only the window's thread can undo it, so wake that thread.
static void dismiss(BOOL attached, DWORD thread)
{
    if (thread == GetCurrentThreadId()) settle();
    else if (attached) PostThreadMessageW(thread, WM_NULL, 0, 0);
}

static void collect(const MSG *message)
{
    const DWORD thread = GetCurrentThreadId();
    EnterCriticalSection(&lock);
    observe();
    BOOL changed = FALSE;
    for (struct Device *device = devices; device; device = device->next) {
        if (!device->attached || device->thread != thread || device->window != message->hwnd) continue;
        if (!DinputMessage(P(&device->input), U(message->message), (int64_t)message->wParam, message->lParam,
                           U(message->time), U(sequence + 1))) continue;
        changed = TRUE;
        if (device->event) SetEvent(device->event);
    }
    // All events of one message share a sequence number.
    if (changed) ++sequence;
    LeaveCriticalSection(&lock);
}

// Messages leaving the queue. A peek that leaves its message there is not input yet.
static LRESULT CALLBACK onMessage(int code, WPARAM removal, LPARAM lParam)
{
    if (code == HC_ACTION && removal == PM_REMOVE) collect((const MSG *)lParam);
    const LRESULT result = CallNextHookEx(NULL, code, removal, lParam);
    settle();
    return result;
}

// Sent messages. These catch a loss even if the window has recovered by the next check.
static LRESULT CALLBACK onCall(int code, WPARAM sender, LPARAM lParam)
{
    if (code == HC_ACTION) {
        const CWPSTRUCT *call = (const CWPSTRUCT *)lParam;
        const BOOL destroyed = call->message == WM_DESTROY;
        const BOOL unfocused = call->message == WM_KILLFOCUS ||
                               (call->message == WM_ACTIVATE && LOWORD(call->wParam) == WA_INACTIVE);
        const BOOL uncaptured = call->message == WM_CAPTURECHANGED && (HWND)call->lParam != call->hwnd;
        if (destroyed || unfocused || uncaptured) {
            const DWORD thread = GetCurrentThreadId();
            EnterCriticalSection(&lock);
            for (struct Device *device = devices; device; device = device->next) {
                if (device->input.phase != Acquired || device->thread != thread || device->window != call->hwnd ||
                    (uncaptured && !device->input.mouse)) continue;
                // The capture may go because the focus already has.
                const BOOL kept = unfocused || (uncaptured && standing(device) == Unacquired);
                lose(device, kept ? Unacquired : Lost);
            }
            LeaveCriticalSection(&lock);
        }
    }
    const LRESULT result = CallNextHookEx(NULL, code, sender, lParam);
    settle();
    return result;
}

// Hooks and capture end with their thread.
static void abandon(void)
{
    const DWORD thread = GetCurrentThreadId();
    EnterCriticalSection(&lock);
    for (struct Device **link = &devices; *link;) {
        struct Device *device = *link;
        if (device->attached && device->thread == thread) {
            if (device->input.phase == Acquired) lose(device, Lost);
            device->attached = device->captured = FALSE;
            device->messages = device->calls = NULL;
            if (!device->refs) {
                *link = device->next;
                destroy(device);
                continue;
            }
        }
        link = &device->next;
    }
    LeaveCriticalSection(&lock);
}

BOOL WINAPI DllMain(HINSTANCE, DWORD reason, LPVOID terminating)
{
    if (reason == DLL_PROCESS_ATTACH) InitializeCriticalSection(&lock);
    else if (reason == DLL_THREAD_DETACH) abandon();
    else if (reason == DLL_PROCESS_DETACH && !terminating) {
        if (rawMouse) closeMouse(rawMouse);
        rawMouse = NULL;
        DeleteCriticalSection(&lock);
    }
    return TRUE;
}

// --- IDirectInputDevice8 --------------------------------------------------------

typedef IDirectInputDevice8W Dev;

static struct Device *deviceOf(Dev *self) { return ((struct Face *)self)->owner; }

static HRESULT WINAPI deviceQuery(Dev *self, REFIID iid, void **out)
{
    return query(deviceOf(self)->faces, iid, &IID_IDirectInputDevice8A, &IID_IDirectInputDevice8W, out);
}

static ULONG WINAPI deviceAddRef(Dev *self)
{
    EnterCriticalSection(&lock);
    const LONG refs = ++deviceOf(self)->refs;
    LeaveCriticalSection(&lock);
    return (ULONG)refs;
}

static ULONG WINAPI deviceRelease(Dev *self)
{
    struct Device *device = deviceOf(self);
    EnterCriticalSection(&lock);
    const LONG refs = --device->refs;
    const BOOL attached = device->attached;
    const DWORD thread = device->thread;
    if (!refs) {
        DinputEnter(P(&device->input), Unacquired);
        closeUnusedMouse();
        if (!attached) unlink(device);
    }
    LeaveCriticalSection(&lock);
    if (!refs) {
        // An attached device is freed by settle or abandon on its window's thread.
        if (attached) dismiss(attached, thread);
        else destroy(device);
    }
    return (ULONG)refs;
}

static HRESULT WINAPI acquire(Dev *self)
{
    struct Device *device = deviceOf(self);
    const DWORD thread = GetCurrentThreadId();
    watch();

    EnterCriticalSection(&lock);
    const HWND window = device->window;
    const BOOL mouse = device->input.mouse != 0;
    HRESULT hr = S_OK;
    if (!device->input.size || !window) hr = DIERR_INVALIDPARAM;
    else if (device->input.phase == Acquired) hr = DI_NOEFFECT;
    else if (device->thread != thread || device->attached) hr = DIERR_OTHERAPPHASPRIO;
    HHOOK messages = NULL, calls = NULL;
    for (struct Device *other = devices; other; other = other->next) {
        if (!other->attached || other->thread != thread) continue;
        messages = other->messages;
        calls = other->calls;
    }
    LeaveCriticalSection(&lock);
    if (hr != S_OK) return hr;

    // Take the capture only if no window of this thread is using it.
    const HWND holder = GetCapture();
    if (GetForegroundWindow() != window || GetFocus() != window || (mouse && holder && holder != window))
        return DIERR_OTHERAPPHASPRIO;
    if (!messages) messages = SetWindowsHookExW(WH_GETMESSAGE, onMessage, NULL, thread);
    if (!calls) calls = SetWindowsHookExW(WH_CALLWNDPROC, onCall, NULL, thread);
    const BOOL hooked = messages && calls;
    const BOOL capture = hooked && mouse && !holder;
    if (capture) SetCapture(window);

    EnterCriticalSection(&lock);
    device->messages = messages;
    device->calls = calls;
    device->captured = capture;
    device->attached = TRUE;
    observe();
    if (!hooked) hr = DIERR_GENERIC;
    else if (standing(device) != Acquired) hr = DIERR_OTHERAPPHASPRIO;
    else {
        if (mouse && !openMouse(window)) hr = DIERR_UNSUPPORTED;
        // The foreground may have changed meanwhile, which also explains a refused grant.
        if (standing(device) != Acquired) hr = DIERR_OTHERAPPHASPRIO;
    }
    if (hr == S_OK) DinputEnter(P(&device->input), Acquired);
    else closeUnusedMouse();
    LeaveCriticalSection(&lock);
    if (hr != S_OK) settle();
    return hr;
}

static HRESULT WINAPI unacquire(Dev *self)
{
    struct Device *device = deviceOf(self);
    EnterCriticalSection(&lock);
    const HRESULT hr = device->input.phase == Acquired ? DI_OK : DI_NOEFFECT;
    const BOOL attached = device->attached;
    const DWORD thread = device->thread;
    DinputEnter(P(&device->input), Unacquired);
    closeUnusedMouse();
    LeaveCriticalSection(&lock);
    dismiss(attached, thread);
    return hr;
}

static HRESULT WINAPI getState(Dev *self, DWORD size, void *out)
{
    struct Device *device = deviceOf(self);
    beginRead(device);
    const HRESULT hr = DinputState(P(&device->input), U(size), P(out));
    endRead();
    return hr;
}

static HRESULT WINAPI getData(Dev *self, DWORD size, DIDEVICEOBJECTDATA *out, DWORD *inOut, DWORD flags)
{
    if (size != sizeof *out || !inOut || (flags & ~DIGDD_PEEK)) return DIERR_INVALIDPARAM;
    struct Device *device = deviceOf(self);
    beginRead(device);
    const HRESULT hr = DinputData(P(&device->input), P(out), P(inOut), U(flags));
    endRead();
    return hr;
}

// Reads fetch mouse motion themselves, so neither device needs polling, which DI_NOEFFECT
// tells the application. Polling a mouse still fetches its motion.
static HRESULT WINAPI poll(Dev *self)
{
    struct Device *device = deviceOf(self);
    beginRead(device);
    const HRESULT hr = DinputStatus(P(&device->input));
    endRead();
    return hr == DI_OK ? DI_NOEFFECT : hr;
}

// The size of the state that a format describes, if it is c_dfDIKeyboard, c_dfDIMouse or
// c_dfDIMouse2, compared by content. Otherwise 0.
static DWORD formatSize(const DIDATAFORMAT *format, BOOL mouse)
{
    if (!format || format->dwSize != sizeof *format || format->dwObjSize != sizeof(DIOBJECTDATAFORMAT) ||
        format->dwFlags != DIDF_RELAXIS || !format->rgodf) return 0;
    const DWORD size = format->dwDataSize, axes = mouse ? 3 : 0;
    if (mouse ? size != sizeof(DIMOUSESTATE) && size != sizeof(DIMOUSESTATE2) : size != 256) return 0;
    if (format->dwNumObjs != size - axes * 3) return 0; // An axis takes four bytes, a button one.
    const GUID *const axisGuids[] = {&GUID_XAxis, &GUID_YAxis, &GUID_ZAxis};
    for (DWORD i = 0; i < format->dwNumObjs; ++i) {
        const DIOBJECTDATAFORMAT *object = &format->rgodf[i];
        const BOOL axis = i < axes;
        const GUID *guid = axis ? axisGuids[i] : mouse ? &GUID_Button : &GUID_Key;
        const DWORD instance = object->dwType & DIDFT_INSTANCEMASK;
        if (object->dwOfs != (axis ? i * 4 : i + axes * 3) || object->dwFlags ||
            (object->dwType & ~(DIDFT_OPTIONAL | DIDFT_INSTANCEMASK)) != (axis ? DIDFT_AXIS : DIDFT_BUTTON) ||
            (instance != DIDFT_ANYINSTANCE && instance != i << 8) ||
            (object->pguid ? !same(object->pguid, guid) : axis)) return 0;
    }
    return size;
}

static HRESULT WINAPI setFormat(Dev *self, const DIDATAFORMAT *format)
{
    struct Device *device = deviceOf(self);
    const DWORD size = formatSize(format, device->input.mouse != 0);
    if (!size) return DIERR_INVALIDPARAM;
    watch();
    EnterCriticalSection(&lock);
    const BOOL busy = device->attached;
    if (!busy) {
        device->input.size = size;
        DinputFlush(P(&device->input));
    }
    LeaveCriticalSection(&lock);
    return busy ? DIERR_ACQUIRED : DI_OK;
}

static HRESULT WINAPI setLevel(Dev *self, HWND window, DWORD flags)
{
    const DWORD access = flags & (DISCL_EXCLUSIVE | DISCL_NONEXCLUSIVE);
    const DWORD place = flags & (DISCL_FOREGROUND | DISCL_BACKGROUND);
    if ((access != DISCL_EXCLUSIVE && access != DISCL_NONEXCLUSIVE) ||
        (place != DISCL_FOREGROUND && place != DISCL_BACKGROUND) ||
        (flags & ~(access | place | DISCL_NOWINKEY))) return DIERR_INVALIDPARAM;
    if (flags != (DISCL_FOREGROUND | DISCL_NONEXCLUSIVE)) return DIERR_UNSUPPORTED;
    const DWORD thread = GetCurrentThreadId();
    if (!window || !IsWindow(window) || GetAncestor(window, GA_ROOT) != window ||
        GetWindowThreadProcessId(window, NULL) != thread) return E_HANDLE;
    struct Device *device = deviceOf(self);
    watch();
    EnterCriticalSection(&lock);
    const BOOL busy = device->attached;
    if (!busy) {
        device->window = window;
        device->thread = thread;
        DinputFlush(P(&device->input)); // Even for the same handle, which may be a new window's.
    }
    LeaveCriticalSection(&lock);
    return busy ? DIERR_ACQUIRED : DI_OK;
}

static HRESULT WINAPI setEvent(Dev *self, HANDLE event)
{
    struct Device *device = deviceOf(self);
    watch();
    EnterCriticalSection(&lock);
    HRESULT hr = DI_OK;
    if (device->attached) hr = DIERR_ACQUIRED;
    else if (event && device->event) hr = DIERR_HANDLEEXISTS;
    else device->event = event;
    LeaveCriticalSection(&lock);
    return hr;
}

// DIPROP_BUFFERSIZE and DIPROP_AXISMODE apply to the whole device, DIPROP_APPDATA to the object
// at an offset in the data format. There are no other properties.
static HRESULT checkProperty(const GUID *property, const DIPROPHEADER *header)
{
    const BOOL appData = property == DIPROP_APPDATA;
    if (!appData && property != DIPROP_BUFFERSIZE && property != DIPROP_AXISMODE) return DIERR_UNSUPPORTED;
    if (!header || header->dwHeaderSize != sizeof *header ||
        header->dwSize != (appData ? sizeof(DIPROPPOINTER) : sizeof(DIPROPDWORD)) ||
        header->dwHow > DIPH_BYUSAGE || (header->dwHow == DIPH_DEVICE && header->dwObj)) return DIERR_INVALIDPARAM;
    if (appData) return header->dwHow == DIPH_BYOFFSET ? DI_OK : DIERR_UNSUPPORTED;
    return header->dwHow == DIPH_DEVICE ? DI_OK : DIERR_INVALIDPARAM;
}

// Does the data format have an object at this offset that the device has too? Without a format
// there are none. Keys are those with a DIK code.
static BOOL hasObject(const struct Input *input, DWORD offset)
{
    static const uint32_t keys[8] = {
        0xFFFFFFFE, 0xFFFFFFFF, 0x01CFFFFF, 0x6A090070, 0x32FF2000, 0x01AD4017, 0xF80FABA0, 0x00003FE8,
    };
    if (offset >= input->size) return FALSE;
    if (!input->mouse) return keys[offset / 32] >> offset % 32 & 1;
    const DWORD buttons = offsetof(DIMOUSESTATE2, rgbButtons);
    return offset < buttons ? offset % sizeof(LONG) == 0 : offset < buttons + 5;
}

static HRESULT getAppData(const struct Input *input, DIPROPPOINTER *property)
{
    const DWORD offset = property->diph.dwObj;
    if (!hasObject(input, offset)) return DIERR_NOTFOUND;
    property->uData = input->appData ? input->appData[offset] : (UINT_PTR)-1;
    return DI_OK;
}

// Also allowed while acquired. Events that are already queued keep the value they have.
static HRESULT setAppData(struct Input *input, const DIPROPPOINTER *property)
{
    const DWORD offset = property->diph.dwObj;
    if (!hasObject(input, offset)) return DIERR_NOTFOUND;
    if (!input->appData) {
        // Room for the larger mouse format too, since the format may change.
        const size_t count = input->mouse ? sizeof(DIMOUSESTATE2) : 256;
        UINT_PTR *table = allocate(count * sizeof *table);
        if (!table) return DIERR_OUTOFMEMORY;
        for (size_t i = 0; i < count; ++i) table[i] = (UINT_PTR)-1;
        input->appData = table;
    }
    input->appData[offset] = property->uData;
    return DI_OK;
}

static HRESULT WINAPI getProperty(Dev *self, REFGUID property, DIPROPHEADER *header)
{
    HRESULT hr = checkProperty(property, header);
    if (FAILED(hr)) return hr;
    const struct Device *device = deviceOf(self);
    EnterCriticalSection(&lock);
    if (property == DIPROP_APPDATA) hr = getAppData(&device->input, (DIPROPPOINTER *)header);
    else ((DIPROPDWORD *)header)->dwData = property == DIPROP_AXISMODE ? DIPROPAXISMODE_REL : device->bufferSize;
    LeaveCriticalSection(&lock);
    return hr;
}

static HRESULT WINAPI setProperty(Dev *self, REFGUID property, const DIPROPHEADER *header)
{
    HRESULT hr = checkProperty(property, header);
    if (FAILED(hr)) return hr;
    struct Device *device = deviceOf(self);
    if (property == DIPROP_APPDATA) {
        EnterCriticalSection(&lock);
        hr = setAppData(&device->input, (const DIPROPPOINTER *)header);
        LeaveCriticalSection(&lock);
        return hr;
    }
    const DWORD data = ((const DIPROPDWORD *)header)->dwData;
    const BOOL axisMode = property == DIPROP_AXISMODE;
    if (axisMode && data > DIPROPAXISMODE_REL) return DIERR_INVALIDPARAM;
    DIDEVICEOBJECTDATA *old = NULL;
    watch();
    EnterCriticalSection(&lock);
    if (device->attached) hr = DIERR_ACQUIRED;
    else if (axisMode) hr = data == DIPROPAXISMODE_REL ? DI_OK : DIERR_UNSUPPORTED; // Axes are always relative.
    else {
        const DWORD capacity = data < MaxEvents ? data : MaxEvents;
        DIDEVICEOBJECTDATA *events = capacity ? allocate(capacity * sizeof *events) : NULL;
        if (capacity && !events) hr = DIERR_OUTOFMEMORY;
        else {
            old = device->input.events;
            device->input.events = events;
            device->input.capacity = capacity;
            device->bufferSize = data;
            DinputFlush(P(&device->input));
        }
    }
    LeaveCriticalSection(&lock);
    release(old);
    return hr;
}

static DWORD deviceType(BOOL mouse)
{
    return mouse ? DI8DEVTYPE_MOUSE | DI8DEVTYPEMOUSE_TRADITIONAL << 8
                 : DI8DEVTYPE_KEYBOARD | DI8DEVTYPEKEYBOARD_PCENH << 8;
}

static HRESULT WINAPI getCaps(Dev *self, DIDEVCAPS *caps)
{
    if (!caps || (caps->dwSize != sizeof *caps && caps->dwSize != sizeof(DIDEVCAPS_DX3))) return DIERR_INVALIDPARAM;
    const BOOL mouse = deviceOf(self)->input.mouse != 0;
    const DWORD size = caps->dwSize;
    clear(caps, size);
    caps->dwSize = size;
    caps->dwFlags = DIDC_ATTACHED;
    caps->dwDevType = deviceType(mouse);
    caps->dwAxes = mouse ? 3 : 0;
    caps->dwButtons = mouse ? 5 : 128; // What Windows reports for any keyboard
    return DI_OK;
}

#define DESCRIBE(type, character, mouseName, keyboardName) do { \
    type *to = out; \
    const character *name = mouse ? mouseName : keyboardName; \
    clear(to, sizeof *to); \
    to->dwSize = sizeof *to; \
    to->guidInstance = to->guidProduct = mouse ? GUID_SysMouse : GUID_SysKeyboard; \
    to->dwDevType = deviceType(mouse); \
    for (int i = 0; name[i]; ++i) to->tszInstanceName[i] = to->tszProductName[i] = name[i]; \
} while (0)

static void describe(BOOL mouse, BOOL wide, void *out)
{
    if (wide) DESCRIBE(DIDEVICEINSTANCEW, WCHAR, L"Mouse", L"Keyboard");
    else DESCRIBE(DIDEVICEINSTANCEA, char, "Mouse", "Keyboard");
}

static HRESULT WINAPI getInfo(Dev *self, DIDEVICEINSTANCEW *out)
{
    const struct Device *device = deviceOf(self);
    const BOOL wide = (const struct Face *)self == &device->faces[1];
    if (!out || out->dwSize != (wide ? sizeof(DIDEVICEINSTANCEW) : sizeof(DIDEVICEINSTANCEA))) return DIERR_INVALIDPARAM;
    describe(device->input.mouse != 0, wide, out);
    return DI_OK;
}

static HRESULT WINAPI deviceInitialize(Dev *, HINSTANCE, DWORD, REFGUID) { return DIERR_ALREADYINITIALIZED; }

#define UNSUPPORTED(name, ...) static HRESULT WINAPI name(__VA_ARGS__) { return DIERR_UNSUPPORTED; }
UNSUPPORTED(enumObjects, Dev *, LPDIENUMDEVICEOBJECTSCALLBACKW, void *, DWORD)
UNSUPPORTED(objectInfo, Dev *, DIDEVICEOBJECTINSTANCEW *, DWORD, DWORD)
UNSUPPORTED(devicePanel, Dev *, HWND, DWORD)
UNSUPPORTED(createEffect, Dev *, REFGUID, LPCDIEFFECT, LPDIRECTINPUTEFFECT *, IUnknown *)
UNSUPPORTED(enumEffects, Dev *, LPDIENUMEFFECTSCALLBACKW, void *, DWORD)
UNSUPPORTED(effectInfo, Dev *, LPDIEFFECTINFOW, REFGUID)
UNSUPPORTED(forceState, Dev *, DWORD *)
UNSUPPORTED(forceCommand, Dev *, DWORD)
UNSUPPORTED(enumCreated, Dev *, LPDIENUMCREATEDEFFECTOBJECTSCALLBACK, void *, DWORD)
UNSUPPORTED(escape, Dev *, LPDIEFFESCAPE)
UNSUPPORTED(sendData, Dev *, DWORD, LPCDIDEVICEOBJECTDATA, DWORD *, DWORD)
UNSUPPORTED(enumFile, Dev *, LPCWSTR, LPDIENUMEFFECTSINFILECALLBACK, void *, DWORD)
UNSUPPORTED(writeFile, Dev *, LPCWSTR, DWORD, LPDIFILEEFFECT, DWORD)
UNSUPPORTED(actionMap, Dev *, LPDIACTIONFORMATW, LPCWSTR, DWORD)
UNSUPPORTED(imageInfo, Dev *, LPDIDEVICEIMAGEINFOHEADERW)

static const IDirectInputDevice8WVtbl deviceMethods = {
    .QueryInterface = deviceQuery, .AddRef = deviceAddRef, .Release = deviceRelease,
    .GetCapabilities = getCaps, .EnumObjects = enumObjects, .GetProperty = getProperty, .SetProperty = setProperty,
    .Acquire = acquire, .Unacquire = unacquire, .GetDeviceState = getState, .GetDeviceData = getData,
    .SetDataFormat = setFormat, .SetEventNotification = setEvent, .SetCooperativeLevel = setLevel,
    .GetObjectInfo = objectInfo, .GetDeviceInfo = getInfo, .RunControlPanel = devicePanel,
    .Initialize = deviceInitialize, .CreateEffect = createEffect, .EnumEffects = enumEffects,
    .GetEffectInfo = effectInfo, .GetForceFeedbackState = forceState, .SendForceFeedbackCommand = forceCommand,
    .EnumCreatedEffectObjects = enumCreated, .Escape = escape, .Poll = poll, .SendDeviceData = sendData,
    .EnumEffectsInFile = enumFile, .WriteEffectToFile = writeFile, .BuildActionMap = actionMap,
    .SetActionMap = actionMap, .GetImageInfo = imageInfo,
};

// --- IDirectInput8 --------------------------------------------------------------

typedef IDirectInput8W Input8;

static struct Factory *factoryOf(Input8 *self) { return ((struct Face *)self)->owner; }
static BOOL isWide(Input8 *self) { return (struct Face *)self == &factoryOf(self)->faces[1]; }

static HRESULT WINAPI factoryQuery(Input8 *self, REFIID iid, void **out)
{
    return query(factoryOf(self)->faces, iid, &IID_IDirectInput8A, &IID_IDirectInput8W, out);
}

static ULONG WINAPI factoryAddRef(Input8 *self)
{
    EnterCriticalSection(&lock);
    const LONG refs = ++factoryOf(self)->refs;
    LeaveCriticalSection(&lock);
    return (ULONG)refs;
}

static ULONG WINAPI factoryRelease(Input8 *self)
{
    EnterCriticalSection(&lock);
    const LONG refs = --factoryOf(self)->refs;
    LeaveCriticalSection(&lock);
    if (!refs) release(factoryOf(self));
    return (ULONG)refs;
}

// Devices do not depend on the factory that made them, and may outlive it.
static HRESULT WINAPI createDevice(Input8 *self, REFGUID guid, LPDIRECTINPUTDEVICE8W *out, IUnknown *outer)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (!guid) return E_POINTER;
    if (outer) return DIERR_NOAGGREGATION;
    const BOOL mouse = same(guid, &GUID_SysMouse);
    if (!mouse && !same(guid, &GUID_SysKeyboard)) return DIERR_DEVICENOTREG;
    struct Device *device = allocate(sizeof *device);
    if (!device) return DIERR_OUTOFMEMORY;
    setFaces(device->faces, &deviceMethods, device);
    device->refs = 1;
    device->input.mouse = mouse;
    EnterCriticalSection(&lock);
    device->next = devices;
    devices = device;
    LeaveCriticalSection(&lock);
    *out = (Dev *)&device->faces[isWide(self)];
    return DI_OK;
}

static HRESULT WINAPI enumDevices(Input8 *self, DWORD type, LPDIENUMDEVICESCALLBACKW callback, void *context, DWORD flags)
{
    const DWORD known = DIEDFL_ATTACHEDONLY | DIEDFL_FORCEFEEDBACK | DIEDFL_INCLUDEALIASES |
                        DIEDFL_INCLUDEPHANTOMS | DIEDFL_INCLUDEHIDDEN;
    if (!callback || (flags & ~known) || type > DI8DEVTYPE_SUPPLEMENTAL ||
        (type > DI8DEVCLASS_GAMECTRL && type < DI8DEVTYPE_DEVICE)) return DIERR_INVALIDPARAM;
    if (flags & DIEDFL_FORCEFEEDBACK) return DI_OK; // Neither device has it.
    const BOOL wide = isWide(self);
    for (int mouse = 1; mouse >= 0; --mouse) {
        if (type != DI8DEVCLASS_ALL && type != (DWORD)(mouse ? DI8DEVCLASS_POINTER : DI8DEVCLASS_KEYBOARD) &&
            type != (DWORD)(mouse ? DI8DEVTYPE_MOUSE : DI8DEVTYPE_KEYBOARD)) continue;
        union { DIDEVICEINSTANCEA ansi; DIDEVICEINSTANCEW wide; } instance;
        describe(mouse, wide, &instance);
        // An A application passed a callback that takes the A structure.
        if (callback(&instance.wide, context) == DIENUM_STOP) break;
    }
    return DI_OK;
}

static HRESULT WINAPI deviceStatus(Input8 *, REFGUID guid)
{
    if (!guid) return E_POINTER;
    return same(guid, &GUID_SysMouse) || same(guid, &GUID_SysKeyboard) ? DI_OK : DIERR_DEVICENOTREG;
}

static HRESULT WINAPI factoryInitialize(Input8 *, HINSTANCE, DWORD) { return DIERR_ALREADYINITIALIZED; }

UNSUPPORTED(factoryPanel, Input8 *, HWND, DWORD)
UNSUPPORTED(findDevice, Input8 *, REFGUID, LPCWSTR, GUID *)
UNSUPPORTED(enumSemantics, Input8 *, LPCWSTR, LPDIACTIONFORMATW, LPDIENUMDEVICESBYSEMANTICSCBW, void *, DWORD)
UNSUPPORTED(configure, Input8 *, LPDICONFIGUREDEVICESCALLBACK, LPDICONFIGUREDEVICESPARAMSW, DWORD, void *)

static const IDirectInput8WVtbl factoryMethods = {
    .QueryInterface = factoryQuery, .AddRef = factoryAddRef, .Release = factoryRelease,
    .CreateDevice = createDevice, .EnumDevices = enumDevices, .GetDeviceStatus = deviceStatus,
    .RunControlPanel = factoryPanel, .Initialize = factoryInitialize, .FindDevice = findDevice,
    .EnumDevicesBySemantics = enumSemantics, .ConfigureDevices = configure,
};

HRESULT WINAPI DirectInput8Create(HINSTANCE instance, DWORD version, REFIID iid, void **out, IUnknown *outer)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (!instance || !iid) return DIERR_INVALIDPARAM;
    if (version > DIRECTINPUT_VERSION) return DIERR_OLDDIRECTINPUTVERSION;
    if (version < DIRECTINPUT_VERSION) return DIERR_BETADIRECTINPUTVERSION;
    if (outer) return DIERR_NOAGGREGATION;
    struct Factory *factory = allocate(sizeof *factory);
    if (!factory) return DIERR_OUTOFMEMORY;
    setFaces(factory->faces, &factoryMethods, factory);
    factory->refs = 1;
    const HRESULT hr = query(factory->faces, iid, &IID_IDirectInput8A, &IID_IDirectInput8W, out);
    factoryRelease((Input8 *)&factory->faces[0]);
    return hr;
}
