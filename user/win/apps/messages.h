// The queue and button state belong to the single GUI thread of this PE.
BOOL WINAPI IsWindow(HWND w) { return w && (w == session.window || AppIsChild(w)); }
HWND AppCreateDialogW(WNDPROC proc, LPCWSTR title, DWORD style, int width, int height, HINSTANCE instance) {
    static const WCHAR name[] = L"#32770";
    WNDCLASSEXW info = {.cbSize=sizeof info, .lpfnWndProc=proc, .lpszClassName=name, .style=CS_DBLCLKS};
    if (session.window || (session.wnd.lpfnWndProc != proc && !RegisterClassExW(&info))) return NULL;
    return CreateWindowExW(0,name,title,style & ~WS_VISIBLE,0,0,width,height,NULL,NULL,instance,NULL);
}
static LONG_PTR window_long(HWND w,int index,LONG_PTR value,BOOL write) {
    LONG_PTR old = 0;
    if (AppChildLong(w,index,value,&old,write)) return old;
    if (!w || w != session.window) { SetLastError(ERROR_INVALID_WINDOW_HANDLE); return 0; }
    LONG_PTR *slot;
    switch (index) {
    case GWL_STYLE: slot=&session.style; break;
    case GWL_EXSTYLE: slot=&session.exStyle; break;
    case GWLP_USERDATA: slot=&session.userData; break;
    case GWLP_WNDPROC:
        old=(LONG_PTR)session.wnd.lpfnWndProc;
        if (write && value) session.wnd.lpfnWndProc=(WNDPROC)value;
        return old;
    default: SetLastError(ERROR_INVALID_INDEX); return 0;
    }
    old=*slot;
    if (write) *slot=value;
    return old;
}
LONG_PTR WINAPI GetWindowLongPtrW(HWND w,int i) { return window_long(w,i,0,FALSE); }
LONG_PTR WINAPI SetWindowLongPtrW(HWND w,int i,LONG_PTR v) { return window_long(w,i,v,TRUE); }
BOOL WINAPI InvalidateRect(HWND w,const RECT *r,BOOL erase) {
    (void)erase;
    return IsWindow(w) && RedrawWindow(session.window,r,NULL,RDW_INVALIDATE);
}
BOOL WINAPI PostMessageW(HWND w,UINT m,WPARAM wp,LPARAM lp) {
    if (w && !IsWindow(w)) { SetLastError(ERROR_INVALID_WINDOW_HANDLE); return FALSE; }
    if (session.count == 64) { SetLastError(ERROR_NOT_ENOUGH_QUOTA); return FALSE; }
    session.queue[(session.head + session.count++) % 64] = (MSG){.hwnd=w,.message=m,.wParam=wp,.lParam=lp};
    return TRUE;
}
HKL WINAPI GetKeyboardLayout(DWORD tid) { return tid ? NULL : (HKL)(UINT_PTR)0x04090409; }
BOOL WINAPI GetKeyboardState(PBYTE state) {
    if (!state) return FALSE;
    __builtin_memcpy(state,session.keys,sizeof session.keys);
    return TRUE;
}
SHORT WINAPI GetAsyncKeyState(int key) { return (unsigned)key < 256 ? (SHORT)((session.keys[key]&128)<<8) : 0; }
UINT WINAPI MapVirtualKeyExW(UINT key,UINT type,HKL layout) {
    static const BYTE vk[] = {0,27,'1','2','3','4','5','6','7','8','9','0',VK_OEM_MINUS,VK_OEM_PLUS,8,9,
        'Q','W','E','R','T','Y','U','I','O','P',VK_OEM_4,VK_OEM_6,13,VK_CONTROL,'A','S','D','F','G','H','J','K','L',
        VK_OEM_1,VK_OEM_7,VK_OEM_3,VK_SHIFT,VK_OEM_5,'Z','X','C','V','B','N','M',VK_OEM_COMMA,VK_OEM_PERIOD,
        VK_OEM_2,VK_RSHIFT,VK_MULTIPLY,VK_MENU,VK_SPACE};
    if (layout && layout != GetKeyboardLayout(0)) return 0;
    if (type == MAPVK_VSC_TO_VK && key < sizeof vk) return vk[key];
    if (type == MAPVK_VK_TO_VSC) for (unsigned i=1;i<sizeof vk;++i) if (key==vk[i]) return i;
    return 0;
}
int WINAPI ToAsciiEx(UINT key,UINT scan,const BYTE *keys,LPWORD out,UINT flags,HKL layout) {
    (void)flags;
    if (!keys || !out || (scan & 0x8000) || (layout && layout != GetKeyboardLayout(0))) return 0;
    BOOL shift=!!(keys[VK_SHIFT]&128);
    if (key >= 'A' && key <= 'Z') *out=(WORD)((keys[VK_CONTROL]&128) ? key-'A'+1 : key + ((shift ^ (keys[VK_CAPITAL]&1)) ? 0 : 32));
    else if (key >= '0' && key <= '9') *out=shift ? ")!@#$%^&*("[key-'0'] : key;
    else if (key >= VK_NUMPAD0 && key <= VK_NUMPAD9) *out='0'+key-VK_NUMPAD0;
    else if (key==VK_SPACE || key==VK_RETURN || key==VK_BACK || key==VK_TAB || key==VK_ESCAPE) *out=(WORD)key;
    else if (key>=VK_MULTIPLY && key<=VK_DIVIDE) *out="*+,-./"[key-VK_MULTIPLY];
    else if (key>=VK_OEM_1 && key<=VK_OEM_3) *out=(shift ? ":+<_>?~" : ";=,-./`")[key-VK_OEM_1];
    else if (key>=VK_OEM_4 && key<=VK_OEM_7) *out=(shift ? "{|}\"" : "[\\]'")[key-VK_OEM_4];
    else return 0;
    return 1;
}
BOOL WINAPI TranslateMessage(const MSG *m) {
    if (!m || (m->message != WM_KEYDOWN && m->message != WM_SYSKEYDOWN)) return FALSE;
    WORD ch;
    if (ToAsciiEx((UINT)m->wParam,HIWORD(m->lParam),session.keys,&ch,0,GetKeyboardLayout(0))) {
        UINT id = m->message == WM_KEYDOWN ? WM_CHAR : WM_SYSCHAR;
        HWND focus = GetFocus();
        return PostMessageW(focus ? focus : m->hwnd,id,ch,m->lParam);
    }
    return TRUE;
}
BOOL WINAPI TrackMouseEvent(LPTRACKMOUSEEVENT event) {
    if (!event || event->cbSize != sizeof *event) return FALSE;
    if (event->dwFlags == TME_QUERY) { *event=(TRACKMOUSEEVENT){.cbSize=sizeof *event}; return TRUE; }
    SetLastError(ERROR_NOT_SUPPORTED);
    return FALSE;
}
