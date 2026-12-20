#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef WINVER
#define WINVER 0x0A00
#endif
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif

#include <windows.h>
#include <commdlg.h>
#include <shellapi.h>
#include <strsafe.h>
#include <wchar.h>

#define APP_CLASS_NAME       L"NestControlWindow"
#define HOST_CLASS_NAME      L"NestGameWindow"
#define WINDOW_TITLE         L"Nest"

#define MAX_PROCESSES        256
#define MAX_POPUPS           128
#define MAX_IGNORED_POPUPS   MAX_POPUPS
#define MAX_TITLE_CHARS      512
#define MAX_PROCESS_CHARS    128
#define MAX_LABEL_CHARS      768

#define ID_PROCESS_LIST      1001
#define ID_ATTACH            1002
#define ID_LAUNCH            1003
#define ID_REFRESH           1004
#define ID_FOCUS             1005
#define ID_DETACH            1006
#define ID_FULLSCREEN        1007
#define ID_STATUS            1008

#define TIMER_PROCESS_LIST  1
#define TIMER_POPUP_SCAN    2
#define TIMER_LAUNCH_POLL   3

#define HOTKEY_FULLSCREEN   0x6101
#define HOTKEY_RETURN       0x6102
#define HOTKEY_MODIFIERS    (MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT)

static HINSTANCE g_instance;
static HWND g_main_window;
static HWND g_host_window;
static HWND g_intro_label;
static HWND g_process_list;
static HWND g_attach_button;
static HWND g_launch_button;
static HWND g_refresh_button;
static HWND g_focus_button;
static HWND g_detach_button;
static HWND g_fullscreen_button;
static HWND g_status_label;
static HWND g_footer_label;

static BOOL g_shutting_down;
static BOOL g_fullscreen;
static BOOL g_toggle_hotkey_registered;
static BOOL g_return_hotkey_registered;
static BOOL g_launch_waiting;
static DWORD g_launch_pid;
static HANDLE g_launch_process;
static ULONGLONG g_launch_deadline;

static WCHAR g_status[512] = L"Ready. Select a running process or launch an .exe.";

typedef struct ProcessEntry {
    DWORD process_id;
    HWND main_window;
    WCHAR title[MAX_TITLE_CHARS];
    WCHAR process_name[MAX_PROCESS_CHARS];
    RECT bounds;
    int width;
    int height;
} ProcessEntry;

typedef struct WindowSnapshot {
    HWND hwnd;
    HWND parent;
    HWND owner;
    LONG_PTR style;
    LONG_PTR extended_style;
    RECT bounds;
    WINDOWPLACEMENT placement;
    BOOL has_placement;
} WindowSnapshot;

typedef struct PopupCandidate {
    WindowSnapshot original;
    RECT root_client_bounds;
} PopupCandidate;

typedef struct PopupState {
    WindowSnapshot original;
    LONG_PTR child_style;
    LONG_PTR child_extended_style;
    RECT root_client_bounds;
    BOOL created_during_session;
} PopupState;

typedef struct SessionState {
    BOOL active;
    DWORD process_id;
    WindowSnapshot root;
    PopupState popups[MAX_POPUPS];
    int popup_count;
    HWND ignored[MAX_IGNORED_POPUPS];
    int ignored_count;
} SessionState;

typedef struct ProcessScanContext {
    ProcessEntry *entries;
    int count;
    int capacity;
    DWORD target_process_id;
    BOOL find_target;
    BOOL found;
    ProcessEntry found_entry;
} ProcessScanContext;

typedef struct PopupCaptureContext {
    HWND root;
    DWORD process_id;
    POINT root_client_origin;
    PopupCandidate candidates[MAX_POPUPS];
    int count;
} PopupCaptureContext;

typedef struct PopupScanContext {
    HWND root;
    DWORD process_id;
    POINT root_client_origin;
    PopupCandidate candidates[MAX_POPUPS];
    int count;
} PopupScanContext;

typedef struct FullscreenSnapshot {
    LONG_PTR style;
    LONG_PTR extended_style;
    WINDOWPLACEMENT placement;
    BOOL valid;
} FullscreenSnapshot;

static ProcessEntry g_processes[MAX_PROCESSES];
static int g_process_count;
static SessionState g_session;
static FullscreenSnapshot g_windowed_snapshot;

static void LayoutMainWindow(HWND window);
static void RefreshProcessList(void);
static ProcessEntry *GetSelectedProcessEntry(void);
static void FocusHostedWindow(void);
static void DetachCurrentApp(void);
static void RestoreSession(BOOL close_host);
static void ResizeHostedWindow(void);
static void UpdatePopupPositions(void);
static void ExitFullscreen(void);

static void SetStatusText(const WCHAR *text)
{
    if (text == NULL) {
        text = L"";
    }
    StringCchCopyW(g_status, ARRAYSIZE(g_status), text);
    if (g_status_label != NULL && IsWindow(g_status_label)) {
        SetWindowTextW(g_status_label, g_status);
    }
}

static void SetStatusForProcess(const WCHAR *prefix, const ProcessEntry *entry)
{
    WCHAR text[512];
    if (entry == NULL) {
        SetStatusText(prefix);
        return;
    }
    StringCchPrintfW(text, ARRAYSIZE(text), L"%s %s (PID %lu)",
                     prefix != NULL ? prefix : L"",
                     entry->process_name,
                     (unsigned long)entry->process_id);
    SetStatusText(text);
}

static void GetClientScreenOrigin(HWND window, POINT *origin)
{
    origin->x = 0;
    origin->y = 0;
    if (!ClientToScreen(window, origin)) {
        RECT bounds;
        if (GetWindowRect(window, &bounds)) {
            origin->x = bounds.left;
            origin->y = bounds.top;
        }
    }
}

static RECT ToRootClientBounds(RECT screen_bounds, POINT root_client_origin)
{
    OffsetRect(&screen_bounds, -root_client_origin.x, -root_client_origin.y);
    return screen_bounds;
}

static RECT ToScreenBounds(RECT root_client_bounds, POINT root_client_origin)
{
    OffsetRect(&root_client_bounds, root_client_origin.x, root_client_origin.y);
    return root_client_bounds;
}

static BOOL RectanglesEqual(const RECT *left, const RECT *right)
{
    return left->left == right->left && left->top == right->top &&
           left->right == right->right && left->bottom == right->bottom;
}

static BOOL CaptureWindowSnapshot(HWND window, WindowSnapshot *snapshot)
{
    if (snapshot == NULL || !IsWindow(window)) {
        return FALSE;
    }

    ZeroMemory(snapshot, sizeof(*snapshot));
    snapshot->hwnd = window;
    snapshot->style = GetWindowLongPtrW(window, GWL_STYLE);
    snapshot->parent = ((DWORD)(ULONG_PTR)snapshot->style & WS_CHILD) != 0 ? GetParent(window) : NULL;
    snapshot->owner = GetWindow(window, GW_OWNER);
    snapshot->extended_style = GetWindowLongPtrW(window, GWL_EXSTYLE);
    if (!GetWindowRect(window, &snapshot->bounds)) {
        return FALSE;
    }
    snapshot->placement.length = sizeof(snapshot->placement);
    snapshot->has_placement = GetWindowPlacement(window, &snapshot->placement);
    return TRUE;
}

static BOOL SetParentChecked(HWND child, HWND parent)
{
    HWND previous_parent;
    DWORD error;

    SetLastError(ERROR_SUCCESS);
    previous_parent = SetParent(child, parent);
    error = GetLastError();
    if (previous_parent == NULL && error != ERROR_SUCCESS) {
        SetLastError(error);
        return FALSE;
    }
    return TRUE;
}

static BOOL SetWindowLongChecked(HWND window, int index, LONG_PTR value)
{
    LONG_PTR previous_value;
    DWORD error;

    SetLastError(ERROR_SUCCESS);
    previous_value = SetWindowLongPtrW(window, index, value);
    error = GetLastError();
    if (previous_value == 0 && error != ERROR_SUCCESS) {
        SetLastError(error);
        return FALSE;
    }
    return TRUE;
}

static BOOL SetWindowBounds(HWND window, RECT bounds, BOOL frame_changed, BOOL show, BOOL raise)
{
    UINT flags = SWP_NOACTIVATE | SWP_NOOWNERZORDER;
    if (!raise) {
        flags |= SWP_NOZORDER;
    }
    if (frame_changed) {
        flags |= SWP_FRAMECHANGED;
    }
    if (show) {
        flags |= SWP_SHOWWINDOW;
    }
    return SetWindowPos(window,
                        raise ? HWND_TOP : NULL,
                        bounds.left,
                        bounds.top,
                        max(1, bounds.right - bounds.left),
                        max(1, bounds.bottom - bounds.top),
                        flags);
}

static LONG_PTR MakeChildStyle(LONG_PTR original_style)
{
    DWORD style = (DWORD)(ULONG_PTR)original_style;
    style &= ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME | WS_SYSMENU |
               WS_MINIMIZE | WS_MAXIMIZE | WS_MINIMIZEBOX | WS_MAXIMIZEBOX |
               WS_BORDER | WS_DLGFRAME);
    style |= WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS;
    return (LONG_PTR)(ULONG_PTR)style;
}

static LONG_PTR MakeChildExtendedStyle(LONG_PTR original_style)
{
    DWORD style = (DWORD)(ULONG_PTR)original_style;
    style &= ~(WS_EX_APPWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_NOPARENTNOTIFY);
    return (LONG_PTR)(ULONG_PTR)style;
}

static void RestoreWindowSnapshot(const WindowSnapshot *snapshot)
{
    if (snapshot == NULL || !IsWindow(snapshot->hwnd)) {
        return;
    }
    if (!SetParentChecked(snapshot->hwnd, snapshot->parent)) {
        return;
    }
    if (!SetWindowLongChecked(snapshot->hwnd, GWL_STYLE, snapshot->style) ||
        !SetWindowLongChecked(snapshot->hwnd, GWL_EXSTYLE, snapshot->extended_style)) {
        return;
    }
    if (snapshot->owner != NULL && IsWindow(snapshot->owner)) {
        SetWindowLongPtrW(snapshot->hwnd, GWLP_HWNDPARENT, (LONG_PTR)snapshot->owner);
    }

    if (snapshot->has_placement) {
        WINDOWPLACEMENT placement = snapshot->placement;
        placement.length = sizeof(placement);
        SetWindowPlacement(snapshot->hwnd, &placement);
        SetWindowPos(snapshot->hwnd, NULL, 0, 0, 0, 0,
                     SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE |
                     SWP_FRAMECHANGED | SWP_NOOWNERZORDER);
    } else {
        SetWindowPos(snapshot->hwnd, NULL,
                     snapshot->bounds.left, snapshot->bounds.top,
                     max(1, snapshot->bounds.right - snapshot->bounds.left),
                     max(1, snapshot->bounds.bottom - snapshot->bounds.top),
                     SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_NOOWNERZORDER);
    }
}

static BOOL IsTrackedPopup(HWND window)
{
    int i;
    for (i = 0; i < g_session.popup_count; ++i) {
        if (g_session.popups[i].original.hwnd == window) {
            return TRUE;
        }
    }
    return FALSE;
}

static BOOL IsIgnoredPopup(HWND window)
{
    int i;
    for (i = 0; i < g_session.ignored_count; ++i) {
        if (g_session.ignored[i] == window) {
            return TRUE;
        }
    }
    return FALSE;
}

static void IgnorePopup(HWND window)
{
    if (IsIgnoredPopup(window) || g_session.ignored_count >= MAX_IGNORED_POPUPS) {
        return;
    }
    g_session.ignored[g_session.ignored_count++] = window;
}

static void RemoveIgnoredPopup(HWND window)
{
    int i;
    for (i = 0; i < g_session.ignored_count; ++i) {
        if (g_session.ignored[i] == window) {
            g_session.ignored[i] = g_session.ignored[g_session.ignored_count - 1];
            --g_session.ignored_count;
            return;
        }
    }
}

static BOOL OwnerChainContains(HWND owner, HWND target)
{
    int hops;
    for (hops = 0; owner != NULL && hops < 64; ++hops) {
        if (owner == target) {
            return TRUE;
        }
        owner = GetWindow(owner, GW_OWNER);
    }
    return FALSE;
}

static BOOL OwnerChainBelongsToSession(HWND owner, HWND root)
{
    int hops;
    for (hops = 0; owner != NULL && hops < 64; ++hops) {
        if (owner == root || IsTrackedPopup(owner)) {
            return TRUE;
        }
        owner = GetWindow(owner, GW_OWNER);
    }
    return FALSE;
}

static BOOL HasPopupStyle(HWND window)
{
    DWORD style = (DWORD)(ULONG_PTR)GetWindowLongPtrW(window, GWL_STYLE);
    return (style & WS_POPUP) != 0;
}

static BOOL AppendPopupCandidate(PopupCandidate *items, int *count, HWND window,
                                 POINT root_client_origin, RECT screen_bounds)
{
    PopupCandidate *candidate;
    if (*count >= MAX_POPUPS) {
        return FALSE;
    }
    candidate = &items[*count];
    if (!CaptureWindowSnapshot(window, &candidate->original)) {
        return FALSE;
    }
    candidate->root_client_bounds = ToRootClientBounds(screen_bounds, root_client_origin);
    ++(*count);
    return TRUE;
}

static BOOL CALLBACK CaptureInitialPopupProc(HWND window, LPARAM parameter)
{
    PopupCaptureContext *context = (PopupCaptureContext *)parameter;
    DWORD process_id = 0;
    HWND owner;
    BOOL linked_by_owner;
    BOOL same_process_popup;
    RECT bounds;

    if (context == NULL || window == context->root ||
        !IsWindowVisible(window) || IsIconic(window)) {
        return TRUE;
    }

    owner = GetWindow(window, GW_OWNER);
    GetWindowThreadProcessId(window, &process_id);
    linked_by_owner = OwnerChainContains(owner, context->root);
    same_process_popup = process_id == context->process_id && HasPopupStyle(window);
    if ((!linked_by_owner && !same_process_popup) ||
        !GetWindowRect(window, &bounds) ||
        bounds.right <= bounds.left || bounds.bottom <= bounds.top) {
        return TRUE;
    }

    AppendPopupCandidate(context->candidates, &context->count, window,
                         context->root_client_origin, bounds);
    return TRUE;
}

static BOOL CALLBACK ScanPopupProc(HWND window, LPARAM parameter)
{
    PopupScanContext *context = (PopupScanContext *)parameter;
    DWORD process_id = 0;
    HWND owner;
    BOOL linked_by_owner;
    BOOL same_process_popup;
    RECT bounds;

    if (context == NULL || window == context->root ||
        IsTrackedPopup(window) || IsIgnoredPopup(window) ||
        !IsWindowVisible(window) || IsIconic(window)) {
        return TRUE;
    }

    owner = GetWindow(window, GW_OWNER);
    GetWindowThreadProcessId(window, &process_id);
    linked_by_owner = OwnerChainBelongsToSession(owner, context->root);
    same_process_popup = owner == NULL &&
                         process_id == context->process_id &&
                         HasPopupStyle(window);
    if ((!linked_by_owner && !same_process_popup) ||
        !GetWindowRect(window, &bounds) ||
        bounds.right <= bounds.left || bounds.bottom <= bounds.top) {
        return TRUE;
    }

    AppendPopupCandidate(context->candidates, &context->count, window,
                         context->root_client_origin, bounds);
    return TRUE;
}

static void AddPopupToSession(const PopupCandidate *candidate, BOOL created_during_session)
{
    PopupState state;
    HWND root;
    RECT bounds;

    if (candidate == NULL || !g_session.active || g_session.popup_count >= MAX_POPUPS ||
        !IsWindow(candidate->original.hwnd) || IsTrackedPopup(candidate->original.hwnd)) {
        return;
    }

    root = g_session.root.hwnd;
    state.original = candidate->original;
    state.child_style = MakeChildStyle(candidate->original.style);
    state.child_extended_style = MakeChildExtendedStyle(candidate->original.extended_style);
    state.root_client_bounds = candidate->root_client_bounds;
    state.created_during_session = created_during_session;

    if (!SetParentChecked(candidate->original.hwnd, root) ||
        !SetWindowLongChecked(candidate->original.hwnd, GWL_STYLE, state.child_style) ||
        !SetWindowLongChecked(candidate->original.hwnd, GWL_EXSTYLE, state.child_extended_style)) {
        RestoreWindowSnapshot(&candidate->original);
        IgnorePopup(candidate->original.hwnd);
        return;
    }

    bounds = state.root_client_bounds;
    if (!SetWindowBounds(candidate->original.hwnd, bounds, TRUE, TRUE, TRUE)) {
        RestoreWindowSnapshot(&candidate->original);
        IgnorePopup(candidate->original.hwnd);
        return;
    }

    g_session.popups[g_session.popup_count++] = state;
    RemoveIgnoredPopup(candidate->original.hwnd);
}

static void ResizeHostedWindow(void)
{
    RECT client;
    if (!g_session.active || !IsWindow(g_host_window) || !IsWindow(g_session.root.hwnd)) {
        return;
    }
    GetClientRect(g_host_window, &client);
    client.left = 0;
    client.top = 0;
    SetWindowBounds(g_session.root.hwnd, client, FALSE, TRUE, FALSE);
    UpdatePopupPositions();
}

static void UpdatePopupPositions(void)
{
    POINT root_origin;
    int i;

    if (!g_session.active || !IsWindow(g_session.root.hwnd)) {
        return;
    }
    GetClientScreenOrigin(g_session.root.hwnd, &root_origin);

    for (i = 0; i < g_session.popup_count; ++i) {
        PopupState *popup = &g_session.popups[i];
        HWND window = popup->original.hwnd;
        RECT screen_bounds;
        RECT desired_bounds;
        DWORD style;
        BOOL needs_reparent;

        if (!IsWindow(window) || !IsWindowVisible(window) || !GetWindowRect(window, &screen_bounds)) {
            continue;
        }

        desired_bounds = ToRootClientBounds(screen_bounds, root_origin);
        style = (DWORD)(ULONG_PTR)GetWindowLongPtrW(window, GWL_STYLE);
        needs_reparent = GetParent(window) != g_session.root.hwnd || (style & WS_CHILD) == 0;
        if (needs_reparent) {
            if (!SetParentChecked(window, g_session.root.hwnd) ||
                !SetWindowLongChecked(window, GWL_STYLE, popup->child_style) ||
                !SetWindowLongChecked(window, GWL_EXSTYLE, popup->child_extended_style)) {
                continue;
            }
        }

        if (needs_reparent || !RectanglesEqual(&desired_bounds, &popup->root_client_bounds)) {
            if (SetWindowBounds(window, desired_bounds, needs_reparent, FALSE, needs_reparent)) {
                popup->root_client_bounds = desired_bounds;
            }
        }
    }
}

static void RemoveClosedPopups(void)
{
    int i = 0;
    while (i < g_session.popup_count) {
        if (IsWindow(g_session.popups[i].original.hwnd)) {
            ++i;
            continue;
        }
        g_session.popups[i] = g_session.popups[g_session.popup_count - 1];
        --g_session.popup_count;
    }

    i = 0;
    while (i < g_session.ignored_count) {
        if (IsWindow(g_session.ignored[i])) {
            ++i;
            continue;
        }
        g_session.ignored[i] = g_session.ignored[g_session.ignored_count - 1];
        --g_session.ignored_count;
    }
}

static void RefreshOwnedPopups(void)
{
    PopupScanContext context;
    int i;

    if (!g_session.active || !IsWindow(g_session.root.hwnd)) {
        return;
    }
    RemoveClosedPopups();
    UpdatePopupPositions();

    ZeroMemory(&context, sizeof(context));
    context.root = g_session.root.hwnd;
    context.process_id = g_session.process_id;
    GetClientScreenOrigin(context.root, &context.root_client_origin);
    EnumWindows(ScanPopupProc, (LPARAM)&context);

    for (i = 0; i < context.count; ++i) {
        AddPopupToSession(&context.candidates[i], TRUE);
    }
}

static void ClearSessionTracking(void)
{
    ZeroMemory(&g_session, sizeof(g_session));
}

static void UpdateSessionControls(void)
{
    if (g_shutting_down) {
        return;
    }
    EnableWindow(g_focus_button, g_session.active);
    EnableWindow(g_detach_button, g_session.active);
    EnableWindow(g_fullscreen_button,
                 g_session.active && (g_toggle_hotkey_registered || g_return_hotkey_registered));
    if (g_attach_button != NULL) {
        EnableWindow(g_attach_button, GetSelectedProcessEntry() != NULL);
    }
}

static void RestoreSession(BOOL close_host)
{
    HWND host = g_host_window;
    BOOL was_active = g_session.active;
    POINT restored_root_origin;
    BOOL has_root_origin = FALSE;
    int i;

    if (g_fullscreen) {
        ExitFullscreen();
    }

    if (was_active) {
        g_session.active = FALSE;
        RestoreWindowSnapshot(&g_session.root);
        if (IsWindow(g_session.root.hwnd)) {
            GetClientScreenOrigin(g_session.root.hwnd, &restored_root_origin);
            has_root_origin = TRUE;
        }

        for (i = g_session.popup_count - 1; i >= 0; --i) {
            PopupState *popup = &g_session.popups[i];
            RestoreWindowSnapshot(&popup->original);
            if (popup->created_during_session && has_root_origin && IsWindow(popup->original.hwnd)) {
                RECT screen_bounds = ToScreenBounds(popup->root_client_bounds, restored_root_origin);
                SetWindowBounds(popup->original.hwnd, screen_bounds, TRUE, FALSE, FALSE);
            }
        }
        ClearSessionTracking();
    }

    if (close_host && IsWindow(host)) {
        DestroyWindow(host);
    }
    if (g_host_window == host && !IsWindow(host)) {
        g_host_window = NULL;
    }

    if (!g_shutting_down) {
        SetStatusText(was_active ? L"Game window restored to its original desktop placement." : L"Ready.");
        UpdateSessionControls();
        RefreshProcessList();
    }
}

static void FocusHostedWindow(void)
{
    HWND root = g_session.root.hwnd;
    DWORD target_thread;
    DWORD current_thread;
    BOOL input_attached = FALSE;

    if (!g_session.active || !IsWindow(root) || !IsWindow(g_host_window)) {
        return;
    }

    target_thread = GetWindowThreadProcessId(root, NULL);
    current_thread = GetCurrentThreadId();
    if (target_thread == 0) {
        return;
    }

    if (target_thread != current_thread) {
        input_attached = AttachThreadInput(current_thread, target_thread, TRUE);
    }

    SetForegroundWindow(g_host_window);
    SetActiveWindow(g_host_window);
    if (target_thread == current_thread || input_attached) {
        SetFocus(root);
    }

    if (input_attached) {
        AttachThreadInput(current_thread, target_thread, FALSE);
    }
}

static BOOL FillProcessEntry(HWND window, DWORD process_id, ProcessEntry *entry)
{
    if (entry == NULL || !IsWindow(window)) {
        return FALSE;
    }

    ZeroMemory(entry, sizeof(*entry));
    entry->process_id = process_id;
    entry->main_window = window;
    if (GetWindowTextW(window, entry->title, ARRAYSIZE(entry->title)) <= 0) {
        StringCchCopyW(entry->title, ARRAYSIZE(entry->title), L"(untitled window)");
    }
    if (!GetWindowRect(window, &entry->bounds)) {
        return FALSE;
    }
    entry->width = entry->bounds.right - entry->bounds.left;
    entry->height = entry->bounds.bottom - entry->bounds.top;
    if (entry->width < 160 || entry->height < 100) {
        return FALSE;
    }

    StringCchPrintfW(entry->process_name, ARRAYSIZE(entry->process_name), L"PID %lu",
                     (unsigned long)process_id);
    {
        HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, process_id);
        if (process != NULL) {
            WCHAR image_path[32768];
            DWORD image_length = ARRAYSIZE(image_path);
            if (QueryFullProcessImageNameW(process, 0, image_path, &image_length)) {
                WCHAR *base = image_path + image_length;
                while (base > image_path && base[-1] != L'\\' && base[-1] != L'/') {
                    --base;
                }
                StringCchCopyW(entry->process_name, ARRAYSIZE(entry->process_name), base);
            }
            CloseHandle(process);
        }
    }
    return TRUE;
}

static int FindProcessIndex(const ProcessEntry *entries, int count, DWORD process_id)
{
    int i;
    for (i = 0; i < count; ++i) {
        if (entries[i].process_id == process_id) {
            return i;
        }
    }
    return -1;
}

static BOOL CALLBACK EnumerateProcessWindowProc(HWND window, LPARAM parameter)
{
    ProcessScanContext *context = (ProcessScanContext *)parameter;
    DWORD process_id = 0;
    ProcessEntry entry;

    if (context == NULL || !IsWindowVisible(window) || IsIconic(window) ||
        GetWindow(window, GW_OWNER) != NULL) {
        return TRUE;
    }

    GetWindowThreadProcessId(window, &process_id);
    if (context->find_target) {
        if (process_id != context->target_process_id ||
            !FillProcessEntry(window, process_id, &context->found_entry)) {
            return TRUE;
        }
        context->found = TRUE;
        return FALSE;
    }

    if (process_id == GetCurrentProcessId() || context->count >= context->capacity ||
        !FillProcessEntry(window, process_id, &entry)) {
        return TRUE;
    }

    {
        int index = FindProcessIndex(context->entries, context->count, process_id);
        if (index < 0) {
            context->entries[context->count++] = entry;
        } else {
            ULONGLONG old_area = (ULONGLONG)context->entries[index].width *
                                 (ULONGLONG)context->entries[index].height;
            ULONGLONG new_area = (ULONGLONG)entry.width * (ULONGLONG)entry.height;
            if (new_area > old_area) {
                context->entries[index] = entry;
            }
        }
    }
    return TRUE;
}

static ProcessEntry *GetSelectedProcessEntry(void)
{
    LRESULT selected;
    LRESULT item_data;
    if (g_process_list == NULL) {
        return NULL;
    }
    selected = SendMessageW(g_process_list, LB_GETCURSEL, 0, 0);
    if (selected == LB_ERR) {
        return NULL;
    }
    item_data = SendMessageW(g_process_list, LB_GETITEMDATA, (WPARAM)selected, 0);
    if (item_data == LB_ERR || item_data < 0 || item_data >= g_process_count) {
        return NULL;
    }
    return &g_processes[item_data];
}

static void RefreshProcessList(void)
{
    ProcessEntry *selected_entry = GetSelectedProcessEntry();
    DWORD selected_process_id = selected_entry != NULL ? selected_entry->process_id : 0;
    ProcessScanContext context;
    int i;

    if (g_process_list == NULL || g_shutting_down) {
        return;
    }

    ZeroMemory(&context, sizeof(context));
    context.entries = g_processes;
    context.capacity = MAX_PROCESSES;
    SendMessageW(g_process_list, WM_SETREDRAW, FALSE, 0);
    SendMessageW(g_process_list, LB_RESETCONTENT, 0, 0);
    EnumWindows(EnumerateProcessWindowProc, (LPARAM)&context);
    g_process_count = context.count;

    for (i = 0; i < g_process_count; ++i) {
        WCHAR label[MAX_LABEL_CHARS];
        LRESULT item;
        StringCchPrintfW(label, ARRAYSIZE(label), L"%s | %s | PID %lu | %d x %d",
                         g_processes[i].process_name,
                         g_processes[i].title,
                         (unsigned long)g_processes[i].process_id,
                         g_processes[i].width,
                         g_processes[i].height);
        item = SendMessageW(g_process_list, LB_ADDSTRING, 0, (LPARAM)label);
        if (item != LB_ERR && item != LB_ERRSPACE) {
            SendMessageW(g_process_list, LB_SETITEMDATA, (WPARAM)item, (LPARAM)i);
            if (g_processes[i].process_id == selected_process_id) {
                SendMessageW(g_process_list, LB_SETCURSEL, (WPARAM)item, 0);
            }
        }
    }

    SendMessageW(g_process_list, WM_SETREDRAW, TRUE, 0);
    InvalidateRect(g_process_list, NULL, TRUE);
    if (g_attach_button != NULL) {
        EnableWindow(g_attach_button, GetSelectedProcessEntry() != NULL);
    }
    if (g_status_label != NULL) {
        InvalidateRect(g_status_label, NULL, TRUE);
    }
}

static BOOL FindVisibleWindowForProcess(DWORD process_id, ProcessEntry *entry)
{
    ProcessScanContext context;
    ZeroMemory(&context, sizeof(context));
    context.find_target = TRUE;
    context.target_process_id = process_id;
    EnumWindows(EnumerateProcessWindowProc, (LPARAM)&context);
    if (!context.found) {
        return FALSE;
    }
    if (entry != NULL) {
        *entry = context.found_entry;
    }
    return TRUE;
}

static void CloseFailedHost(HWND host, const WindowSnapshot *root_snapshot)
{
    if (root_snapshot != NULL) {
        RestoreWindowSnapshot(root_snapshot);
    }
    if (IsWindow(host)) {
        DestroyWindow(host);
    }
    if (g_host_window == host) {
        g_host_window = NULL;
    }
}

static void AttachProcess(const ProcessEntry *entry)
{
    ProcessEntry selected;
    WindowSnapshot root_snapshot;
    PopupCaptureContext popup_context;
    HWND host;
    DWORD process_id;
    RECT host_client;
    WCHAR host_title[MAX_LABEL_CHARS];
    int i;

    if (entry == NULL || !IsWindow(entry->main_window)) {
        MessageBoxW(g_main_window, L"That process window has closed. Refresh the process list and choose another.",
                    L"Nest", MB_OK | MB_ICONINFORMATION);
        RefreshProcessList();
        return;
    }
    selected = *entry;
    process_id = selected.process_id;
    if (process_id == GetCurrentProcessId()) {
        MessageBoxW(g_main_window, L"Nest cannot attach one of its own windows.",
                    L"Nest", MB_OK | MB_ICONINFORMATION);
        return;
    }
    if (g_session.active) {
        RestoreSession(TRUE);
    }
    if (!IsWindow(selected.main_window) ||
        !CaptureWindowSnapshot(selected.main_window, &root_snapshot)) {
        MessageBoxW(g_main_window, L"Windows could not inspect that app window.",
                    L"Could not attach process", MB_OK | MB_ICONWARNING);
        RefreshProcessList();
        return;
    }

    ZeroMemory(&popup_context, sizeof(popup_context));
    popup_context.root = selected.main_window;
    popup_context.process_id = process_id;
    GetClientScreenOrigin(selected.main_window, &popup_context.root_client_origin);
    EnumWindows(CaptureInitialPopupProc, (LPARAM)&popup_context);

    StringCchPrintfW(host_title, ARRAYSIZE(host_title), L"Nest - %s - %s",
                     selected.process_name, selected.title);
    host = CreateWindowExW(WS_EX_APPWINDOW,
                           HOST_CLASS_NAME,
                           host_title,
                           WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
                           CW_USEDEFAULT, CW_USEDEFAULT, 1280, 800,
                           NULL, NULL, g_instance, NULL);
    if (host == NULL) {
        MessageBoxW(g_main_window, L"Windows could not create a separate game window.",
                    L"Could not attach process", MB_OK | MB_ICONWARNING);
        return;
    }

    if (!SetParentChecked(selected.main_window, host) ||
        !SetWindowLongChecked(selected.main_window, GWL_STYLE, MakeChildStyle(root_snapshot.style)) ||
        !SetWindowLongChecked(selected.main_window, GWL_EXSTYLE, MakeChildExtendedStyle(root_snapshot.extended_style))) {
        CloseFailedHost(host, &root_snapshot);
        MessageBoxW(g_main_window,
                    L"Windows could not attach this process. Try windowed or borderless mode and run Nest at the same privilege level.",
                    L"Could not attach process", MB_OK | MB_ICONWARNING);
        return;
    }

    GetClientRect(host, &host_client);
    host_client.left = 0;
    host_client.top = 0;
    if (!SetWindowBounds(selected.main_window, host_client, TRUE, TRUE, TRUE)) {
        CloseFailedHost(host, &root_snapshot);
        MessageBoxW(g_main_window, L"Windows could not size the app in its separate host window.",
                    L"Could not attach process", MB_OK | MB_ICONWARNING);
        return;
    }

    g_session.active = TRUE;
    g_session.process_id = process_id;
    g_session.root = root_snapshot;
    g_host_window = host;

    for (i = 0; i < popup_context.count; ++i) {
        AddPopupToSession(&popup_context.candidates[i], FALSE);
    }

    ShowWindow(host, SW_SHOW);
    UpdateWindow(host);
    SetForegroundWindow(host);
    FocusHostedWindow();
    SetStatusForProcess(L"Attached in its own window:", &selected);
    UpdateSessionControls();
    RefreshProcessList();
    RefreshOwnedPopups();
}

static void FinishLaunchWait(const WCHAR *status)
{
    KillTimer(g_main_window, TIMER_LAUNCH_POLL);
    if (g_launch_process != NULL) {
        CloseHandle(g_launch_process);
        g_launch_process = NULL;
    }
    g_launch_waiting = FALSE;
    g_launch_pid = 0;
    SetStatusText(status);
}

static void PollLaunch(void)
{
    ProcessEntry entry;
    DWORD wait_result = WAIT_TIMEOUT;

    if (!g_launch_waiting) {
        return;
    }
    if (FindVisibleWindowForProcess(g_launch_pid, &entry)) {
        FinishLaunchWait(L"App window found. Opening it in a separate Nest window.");
        AttachProcess(&entry);
        return;
    }

    if (g_launch_process != NULL) {
        wait_result = WaitForSingleObject(g_launch_process, 0);
    }
    if (GetTickCount64() >= g_launch_deadline) {
        FinishLaunchWait(L"No app window appeared. Select its process from the list if it is running.");
        RefreshProcessList();
    } else if (wait_result == WAIT_OBJECT_0) {
        FinishLaunchWait(L"The launcher closed. Select the started app's process manually if needed.");
        RefreshProcessList();
    }
}

static void LaunchApplication(void)
{
    WCHAR path[32768];
    OPENFILENAMEW dialog;
    SHELLEXECUTEINFOW execute_info;

    ZeroMemory(path, sizeof(path));
    ZeroMemory(&dialog, sizeof(dialog));
    dialog.lStructSize = sizeof(dialog);
    dialog.hwndOwner = g_main_window;
    dialog.lpstrFilter = L"Windows applications (*.exe)\0*.exe\0\0";
    dialog.lpstrFile = path;
    dialog.lpstrDefExt = L"exe";
    dialog.nMaxFile = ARRAYSIZE(path);
    dialog.Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_EXPLORER | OFN_NOCHANGEDIR;
    dialog.lpstrTitle = L"Choose a Windows app to launch";
    if (!GetOpenFileNameW(&dialog)) {
        return;
    }

    ZeroMemory(&execute_info, sizeof(execute_info));
    execute_info.cbSize = sizeof(execute_info);
    execute_info.fMask = SEE_MASK_NOCLOSEPROCESS;
    execute_info.hwnd = g_main_window;
    execute_info.lpVerb = L"open";
    execute_info.lpFile = path;
    execute_info.nShow = SW_SHOWNORMAL;
    if (!ShellExecuteExW(&execute_info) || execute_info.hProcess == NULL) {
        MessageBoxW(g_main_window, L"Windows could not start that executable.",
                    L"Could not launch app", MB_OK | MB_ICONWARNING);
        return;
    }

    if (g_launch_process != NULL) {
        CloseHandle(g_launch_process);
    }
    g_launch_process = execute_info.hProcess;
    g_launch_pid = GetProcessId(g_launch_process);
    if (g_launch_pid == 0) {
        FinishLaunchWait(L"The app started, but Windows could not track its process.");
        RefreshProcessList();
        return;
    }
    g_launch_deadline = GetTickCount64() + 45000ULL;
    g_launch_waiting = TRUE;
    SetStatusText(L"Launching app. Waiting for its process window...");
    SetTimer(g_main_window, TIMER_LAUNCH_POLL, 500, NULL);
}

static void EnterFullscreen(void)
{
    HMONITOR monitor;
    MONITORINFO monitor_info;
    if (g_fullscreen || !IsWindow(g_host_window)) {
        return;
    }
    if (!g_toggle_hotkey_registered && !g_return_hotkey_registered) {
        SetStatusText(L"Fullscreen is unavailable because neither return shortcut could be reserved.");
        return;
    }

    ZeroMemory(&g_windowed_snapshot, sizeof(g_windowed_snapshot));
    g_windowed_snapshot.style = GetWindowLongPtrW(g_host_window, GWL_STYLE);
    g_windowed_snapshot.extended_style = GetWindowLongPtrW(g_host_window, GWL_EXSTYLE);
    g_windowed_snapshot.placement.length = sizeof(g_windowed_snapshot.placement);
    g_windowed_snapshot.valid = GetWindowPlacement(g_host_window, &g_windowed_snapshot.placement);
    if (!g_windowed_snapshot.valid) {
        SetStatusText(L"Windows could not save the game window placement.");
        return;
    }

    monitor = MonitorFromWindow(g_host_window, MONITOR_DEFAULTTONEAREST);
    ZeroMemory(&monitor_info, sizeof(monitor_info));
    monitor_info.cbSize = sizeof(monitor_info);
    if (!GetMonitorInfoW(monitor, &monitor_info)) {
        g_windowed_snapshot.valid = FALSE;
        return;
    }

    g_fullscreen = TRUE;
    SetWindowLongPtrW(g_host_window, GWL_STYLE,
                      WS_POPUP | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS);
    SetWindowPos(g_host_window, HWND_TOP,
                 monitor_info.rcMonitor.left, monitor_info.rcMonitor.top,
                 monitor_info.rcMonitor.right - monitor_info.rcMonitor.left,
                 monitor_info.rcMonitor.bottom - monitor_info.rcMonitor.top,
                 SWP_FRAMECHANGED | SWP_SHOWWINDOW | SWP_NOOWNERZORDER);
    FocusHostedWindow();
}

static void ExitFullscreen(void)
{
    if (!g_fullscreen || !g_windowed_snapshot.valid) {
        return;
    }

    g_fullscreen = FALSE;
    if (IsWindow(g_host_window)) {
        SetWindowLongPtrW(g_host_window, GWL_STYLE, g_windowed_snapshot.style);
        SetWindowLongPtrW(g_host_window, GWL_EXSTYLE, g_windowed_snapshot.extended_style);
        {
            WINDOWPLACEMENT placement = g_windowed_snapshot.placement;
            placement.length = sizeof(placement);
            SetWindowPlacement(g_host_window, &placement);
        }
        SetWindowPos(g_host_window, NULL, 0, 0, 0, 0,
                     SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE |
                     SWP_FRAMECHANGED | SWP_NOOWNERZORDER);
    }
    g_windowed_snapshot.valid = FALSE;
}

static void ToggleFullscreen(void)
{
    if (g_fullscreen) {
        ExitFullscreen();
    } else {
        EnterFullscreen();
    }
}

static void DetachCurrentApp(void)
{
    if (!g_session.active) {
        return;
    }
    RestoreSession(TRUE);
}

static HWND CreateNativeButton(HWND parent, int id, const WCHAR *text)
{
    return CreateWindowExW(0, L"BUTTON", text,
                           WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON,
                           0, 0, 1, 1, parent, (HMENU)(INT_PTR)id, g_instance, NULL);
}

static void CreateMainControls(HWND window)
{
    g_intro_label = CreateWindowExW(0, L"STATIC",
                                    L"Running app processes (one main window per process):",
                                    WS_CHILD | WS_VISIBLE | SS_LEFT,
                                    0, 0, 1, 1, window, NULL, g_instance, NULL);
    g_process_list = CreateWindowExW(WS_EX_CLIENTEDGE, L"LISTBOX", NULL,
                                     WS_CHILD | WS_VISIBLE | WS_VSCROLL | WS_TABSTOP |
                                     LBS_NOTIFY | LBS_HASSTRINGS | LBS_NOINTEGRALHEIGHT,
                                     0, 0, 1, 1, window, (HMENU)(INT_PTR)ID_PROCESS_LIST,
                                     g_instance, NULL);
    g_attach_button = CreateNativeButton(window, ID_ATTACH, L"Attach in new window");
    g_launch_button = CreateNativeButton(window, ID_LAUNCH, L"Launch .exe...");
    g_refresh_button = CreateNativeButton(window, ID_REFRESH, L"Refresh");
    g_focus_button = CreateNativeButton(window, ID_FOCUS, L"Focus game");
    g_detach_button = CreateNativeButton(window, ID_DETACH, L"Detach game");
    g_fullscreen_button = CreateNativeButton(window, ID_FULLSCREEN, L"Fullscreen");
    g_status_label = CreateWindowExW(0, L"STATIC", g_status,
                                     WS_CHILD | WS_VISIBLE | SS_LEFT,
                                     0, 0, 1, 1, window, (HMENU)(INT_PTR)ID_STATUS,
                                     g_instance, NULL);
    g_footer_label = CreateWindowExW(0, L"STATIC",
                                     L"Each attached process gets its own top-level window. Containment is not a security sandbox.",
                                     WS_CHILD | WS_VISIBLE | SS_LEFT,
                                     0, 0, 1, 1, window, NULL, g_instance, NULL);

    EnableWindow(g_attach_button, FALSE);
    EnableWindow(g_focus_button, FALSE);
    EnableWindow(g_detach_button, FALSE);
    EnableWindow(g_fullscreen_button, FALSE);
}

static void LayoutMainWindow(HWND window)
{
    RECT client;
    int dpi;
    int width;
    int height;
    int margin;
    int header_height;
    int row_height;
    int gap;
    int button_y;
    int status_y;
    int footer_y;
    int list_top;
    int list_bottom;
    int x;

    if (window == NULL || g_process_list == NULL) {
        return;
    }
    GetClientRect(window, &client);
    width = client.right - client.left;
    height = client.bottom - client.top;
    dpi = (int)GetDpiForWindow(window);
    if (dpi <= 0) dpi = 96;
    margin = MulDiv(12, dpi, 96);
    header_height = MulDiv(20, dpi, 96);
    row_height = MulDiv(28, dpi, 96);
    gap = MulDiv(8, dpi, 96);
    list_top = margin + header_height + MulDiv(8, dpi, 96);
    button_y = height - margin - row_height - MulDiv(54, dpi, 96);
    status_y = button_y + row_height + MulDiv(5, dpi, 96);
    footer_y = height - margin - MulDiv(18, dpi, 96);
    list_bottom = button_y - MulDiv(8, dpi, 96);

    MoveWindow(g_intro_label, margin, margin,
               max(1, width - margin * 2), header_height, TRUE);
    MoveWindow(g_process_list, margin, list_top,
               max(1, width - margin * 2), max(MulDiv(90, dpi, 96), list_bottom - list_top), TRUE);

    x = margin;
    MoveWindow(g_attach_button, x, button_y, MulDiv(148, dpi, 96), row_height, TRUE);
    x += MulDiv(148, dpi, 96) + gap;
    MoveWindow(g_launch_button, x, button_y, MulDiv(112, dpi, 96), row_height, TRUE);
    x += MulDiv(112, dpi, 96) + gap;
    MoveWindow(g_refresh_button, x, button_y, MulDiv(78, dpi, 96), row_height, TRUE);
    x += MulDiv(78, dpi, 96) + gap;
    MoveWindow(g_focus_button, x, button_y, MulDiv(92, dpi, 96), row_height, TRUE);
    x += MulDiv(92, dpi, 96) + gap;
    MoveWindow(g_detach_button, x, button_y, MulDiv(88, dpi, 96), row_height, TRUE);
    x += MulDiv(88, dpi, 96) + gap;
    MoveWindow(g_fullscreen_button, x, button_y, MulDiv(94, dpi, 96), row_height, TRUE);

    MoveWindow(g_status_label, margin, status_y,
               max(1, width - margin * 2), MulDiv(20, dpi, 96), TRUE);
    MoveWindow(g_footer_label, margin, footer_y,
               max(1, width - margin * 2), MulDiv(18, dpi, 96), TRUE);
}

static void StartHotkeys(HWND window)
{
    UINT modifiers = HOTKEY_MODIFIERS;
    BOOL fullscreen_available;
    g_toggle_hotkey_registered = RegisterHotKey(window, HOTKEY_FULLSCREEN, modifiers, 'F');
    g_return_hotkey_registered = RegisterHotKey(window, HOTKEY_RETURN, modifiers, 'Q');
    fullscreen_available = g_toggle_hotkey_registered || g_return_hotkey_registered;
    EnableWindow(g_fullscreen_button, fullscreen_available && g_session.active);
}

static LRESULT CALLBACK HostWindowProc(HWND window, UINT message, WPARAM w_param, LPARAM l_param)
{
    switch (message) {
    case WM_CREATE:
        g_host_window = window;
        return 0;
    case WM_SIZE:
        ResizeHostedWindow();
        return 0;
    case WM_SETFOCUS:
        FocusHostedWindow();
        return 0;
    case WM_MOUSEACTIVATE:
        FocusHostedWindow();
        return MA_ACTIVATE;
    case WM_ACTIVATE:
        if (LOWORD(w_param) != WA_INACTIVE) {
            FocusHostedWindow();
        }
        return DefWindowProcW(window, message, w_param, l_param);
    case WM_PARENTNOTIFY:
        switch (LOWORD(w_param)) {
        case WM_LBUTTONDOWN:
        case WM_RBUTTONDOWN:
        case WM_MBUTTONDOWN:
        case WM_XBUTTONDOWN:
            FocusHostedWindow();
            break;
        default:
            break;
        }
        return DefWindowProcW(window, message, w_param, l_param);
    case WM_DPICHANGED: {
        RECT *suggested = (RECT *)l_param;
        SetWindowPos(window, NULL, suggested->left, suggested->top,
                     suggested->right - suggested->left,
                     suggested->bottom - suggested->top,
                     SWP_NOZORDER | SWP_NOACTIVATE);
        return 0;
    }
    case WM_CLOSE:
        if (g_fullscreen) {
            ExitFullscreen();
        }
        DestroyWindow(window);
        return 0;
    case WM_DESTROY:
        if (g_session.active && g_host_window == window) {
            RestoreSession(FALSE);
        }
        if (g_host_window == window) {
            g_host_window = NULL;
        }
        return 0;
    default:
        return DefWindowProcW(window, message, w_param, l_param);
    }
}

static LRESULT CALLBACK MainWindowProc(HWND window, UINT message, WPARAM w_param, LPARAM l_param)
{
    switch (message) {
    case WM_CREATE:
        g_main_window = window;
        CreateMainControls(window);
        SetTimer(window, TIMER_PROCESS_LIST, 4000, NULL);
        SetTimer(window, TIMER_POPUP_SCAN, 200, NULL);
        RefreshProcessList();
        LayoutMainWindow(window);
        StartHotkeys(window);
        return 0;
    case WM_SIZE:
        LayoutMainWindow(window);
        return 0;
    case WM_DPICHANGED: {
        RECT *suggested = (RECT *)l_param;
        SetWindowPos(window, NULL, suggested->left, suggested->top,
                     suggested->right - suggested->left,
                     suggested->bottom - suggested->top,
                     SWP_NOZORDER | SWP_NOACTIVATE);
        LayoutMainWindow(window);
        return 0;
    }
    case WM_GETMINMAXINFO: {
        MINMAXINFO *info = (MINMAXINFO *)l_param;
        int dpi = (int)GetDpiForWindow(window);
        if (dpi <= 0) dpi = 96;
        info->ptMinTrackSize.x = MulDiv(760, dpi, 96);
        info->ptMinTrackSize.y = MulDiv(480, dpi, 96);
        return 0;
    }
    case WM_COMMAND: {
        int control_id = LOWORD(w_param);
        int notification = HIWORD(w_param);
        if (control_id == ID_PROCESS_LIST && notification == LBN_SELCHANGE) {
            EnableWindow(g_attach_button, GetSelectedProcessEntry() != NULL);
            return 0;
        }
        if (control_id == ID_PROCESS_LIST && notification == LBN_DBLCLK) {
            ProcessEntry *entry = GetSelectedProcessEntry();
            if (entry != NULL) AttachProcess(entry);
            return 0;
        }
        if (notification != BN_CLICKED) {
            return 0;
        }
        switch (control_id) {
        case ID_ATTACH: {
            ProcessEntry *entry = GetSelectedProcessEntry();
            if (entry != NULL) AttachProcess(entry);
            break;
        }
        case ID_LAUNCH:
            LaunchApplication();
            break;
        case ID_REFRESH:
            RefreshProcessList();
            break;
        case ID_FOCUS:
            FocusHostedWindow();
            break;
        case ID_DETACH:
            DetachCurrentApp();
            break;
        case ID_FULLSCREEN:
            ToggleFullscreen();
            break;
        default:
            break;
        }
        return 0;
    }
    case WM_TIMER:
        if (w_param == TIMER_PROCESS_LIST) {
            if (g_session.active && !IsWindow(g_session.root.hwnd)) {
                RestoreSession(TRUE);
            }
            RefreshProcessList();
            return 0;
        }
        if (w_param == TIMER_POPUP_SCAN) {
            RefreshOwnedPopups();
            return 0;
        }
        if (w_param == TIMER_LAUNCH_POLL) {
            PollLaunch();
            return 0;
        }
        break;
    case WM_HOTKEY:
        if ((int)w_param == HOTKEY_FULLSCREEN) {
            ToggleFullscreen();
            return 0;
        }
        if ((int)w_param == HOTKEY_RETURN && g_fullscreen) {
            ExitFullscreen();
            return 0;
        }
        break;
    case WM_CLOSE:
        DestroyWindow(window);
        return 0;
    case WM_DESTROY:
        g_shutting_down = TRUE;
        KillTimer(window, TIMER_PROCESS_LIST);
        KillTimer(window, TIMER_POPUP_SCAN);
        KillTimer(window, TIMER_LAUNCH_POLL);
        if (g_toggle_hotkey_registered) UnregisterHotKey(window, HOTKEY_FULLSCREEN);
        if (g_return_hotkey_registered) UnregisterHotKey(window, HOTKEY_RETURN);
        g_toggle_hotkey_registered = FALSE;
        g_return_hotkey_registered = FALSE;
        if (g_session.active || IsWindow(g_host_window)) {
            RestoreSession(TRUE);
        }
        if (g_launch_process != NULL) {
            CloseHandle(g_launch_process);
            g_launch_process = NULL;
        }
        PostQuitMessage(0);
        return 0;
    default:
        break;
    }
    return DefWindowProcW(window, message, w_param, l_param);
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous_instance, PWSTR command_line, int show_command)
{
    WNDCLASSEXW main_class;
    WNDCLASSEXW host_class;
    HWND window;
    MSG message;
    int message_result;

    (void)previous_instance;
    (void)command_line;
    g_instance = instance;

    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

    ZeroMemory(&main_class, sizeof(main_class));
    main_class.cbSize = sizeof(main_class);
    main_class.style = CS_HREDRAW | CS_VREDRAW;
    main_class.lpfnWndProc = MainWindowProc;
    main_class.hInstance = instance;
    main_class.hCursor = LoadCursorW(NULL, IDC_ARROW);
    main_class.hIcon = LoadIconW(NULL, IDI_APPLICATION);
    main_class.hIconSm = LoadIconW(NULL, IDI_APPLICATION);
    main_class.lpszClassName = APP_CLASS_NAME;
    main_class.hbrBackground = (HBRUSH)(COLOR_WINDOW + 1);
    if (!RegisterClassExW(&main_class)) {
        MessageBoxW(NULL, L"Could not register the Nest control window.", WINDOW_TITLE, MB_OK | MB_ICONERROR);
        return 1;
    }

    ZeroMemory(&host_class, sizeof(host_class));
    host_class.cbSize = sizeof(host_class);
    host_class.style = CS_HREDRAW | CS_VREDRAW;
    host_class.lpfnWndProc = HostWindowProc;
    host_class.hInstance = instance;
    host_class.hCursor = LoadCursorW(NULL, IDC_ARROW);
    host_class.hIcon = LoadIconW(NULL, IDI_APPLICATION);
    host_class.hIconSm = LoadIconW(NULL, IDI_APPLICATION);
    host_class.lpszClassName = HOST_CLASS_NAME;
    host_class.hbrBackground = (HBRUSH)(COLOR_WINDOW + 1);
    if (!RegisterClassExW(&host_class)) {
        MessageBoxW(NULL, L"Could not register the game host window.", WINDOW_TITLE, MB_OK | MB_ICONERROR);
        return 1;
    }

    window = CreateWindowExW(WS_EX_APPWINDOW,
                             APP_CLASS_NAME,
                             WINDOW_TITLE,
                             WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
                             CW_USEDEFAULT, CW_USEDEFAULT, 900, 620,
                             NULL, NULL, instance, NULL);
    if (window == NULL) {
        MessageBoxW(NULL, L"Could not create the Nest control window.", WINDOW_TITLE, MB_OK | MB_ICONERROR);
        return 1;
    }

    ShowWindow(window, show_command);
    UpdateWindow(window);
    while ((message_result = (int)GetMessageW(&message, NULL, 0, 0)) > 0) {
        TranslateMessage(&message);
        DispatchMessageW(&message);
    }
    return message_result == -1 ? 1 : (int)message.wParam;
}
