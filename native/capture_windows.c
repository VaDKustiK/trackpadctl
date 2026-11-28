#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cfgmgr32.h>
#include <setupapi.h>
#include <limits.h>
#include <stdlib.h>
#include "trackpad.h"

enum {
    CAP_COLLECTION = 1, CAP_HID, CAP_MOUSE, CAP_REMOVED, CAP_POLL,
    CAP_DURATION = 1, CAP_INTERRUPTED, CAP_DEVICE_REMOVED
};

typedef int (__cdecl *capture_callback)(unsigned kind, unsigned source, uint64_t us,
                                         const void *data, unsigned size);

typedef struct {
    uint32_t type;
    uint16_t page, usage;
    uint32_t observable, registration_error;
} collection_info;

typedef struct {
    HANDLE device;
    collection_info info;
    unsigned index;
} collection;

typedef struct {
    int32_t x, y;
    uint16_t movement_flags, button_flags;
    int16_t vertical, horizontal;
} mouse_sample;

typedef struct {
    unsigned reason, read_errors;
    uint64_t elapsed_us;
} capture_end;

typedef struct {
    collection *collections;
    unsigned count;
    capture_callback notify;
    capture_end end;
    LARGE_INTEGER start, frequency;
    BYTE *buffer;
    UINT capacity;
} session;

_Static_assert(sizeof(collection_info) == 16, "collection callback ABI");
_Static_assert(sizeof(mouse_sample) == 16, "mouse callback ABI");
_Static_assert(sizeof(capture_end) == 16, "capture result ABI");

static DWORD last_error(void)
{
    DWORD error = GetLastError();
    return error ? error : ERROR_GEN_FAILURE;
}

static int belongs_to(HDEVINFO set, const WCHAR *path, DEVINST target)
{
    SP_DEVICE_INTERFACE_DATA entry = { .cbSize = sizeof(entry) };
    if (!SetupDiOpenDeviceInterfaceW(set, path, 0, &entry))
        return 0;

    SP_DEVINFO_DATA info = { .cbSize = sizeof(info) };
    if (!SetupDiGetDeviceInterfaceDetailW(set, &entry, NULL, 0, NULL, &info) &&
        GetLastError() != ERROR_INSUFFICIENT_BUFFER)
        return 0;

    DEVINST node = info.DevInst, parent;
    do {
        if (node == target)
            return 1;
        if (CM_Get_Parent(&parent, node, 0) != CR_SUCCESS || parent == node)
            return 0;
        node = parent;
    } while (node);
    return 0;
}

static int describe(HDEVINFO set, RAWINPUTDEVICELIST entry, DEVINST target, collection *item)
{
    if (entry.dwType != RIM_TYPEMOUSE && entry.dwType != RIM_TYPEHID)
        return 0;

    UINT length = 0;
    if (GetRawInputDeviceInfoW(entry.hDevice, RIDI_DEVICENAME, NULL, &length) == UINT_MAX ||
        !length || length > 32768)
        return 0;
    WCHAR *path = calloc((size_t)length + 1, sizeof(*path));
    if (!path)
        return 0;
    int matches = GetRawInputDeviceInfoW(entry.hDevice, RIDI_DEVICENAME, path, &length) != UINT_MAX &&
                  belongs_to(set, path, target);
    free(path);
    if (!matches)
        return 0;

    collection_info metadata = { .type = entry.dwType, .page = 1, .usage = 2, .observable = 1 };
    if (entry.dwType == RIM_TYPEHID) {
        RID_DEVICE_INFO info = { .cbSize = sizeof(info) };
        UINT bytes = sizeof(info);
        if (GetRawInputDeviceInfoW(entry.hDevice, RIDI_DEVICEINFO, &info, &bytes) == UINT_MAX ||
            info.dwType != RIM_TYPEHID)
            return 0;
        metadata.page = info.hid.usUsagePage;
        metadata.usage = info.hid.usUsage;
        metadata.observable = metadata.page >= 0xff00 || (metadata.page == 0x0d && metadata.usage == 5);
    }
    item->device = entry.hDevice;
    item->info = metadata;
    return 1;
}

static DWORD scan(const WCHAR *id, session *capture)
{
    DEVINST target;
    if (CM_Locate_DevNodeW(&target, (DEVINSTID_W)id, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS)
        return ERROR_NOT_FOUND;

    for (int attempt = 0; attempt < 5; ++attempt) {
        UINT count = 0;
        if (GetRawInputDeviceList(NULL, &count, sizeof(RAWINPUTDEVICELIST)) != 0)
            return last_error();
        if (!count)
            return ERROR_SUCCESS;

        RAWINPUTDEVICELIST *list = calloc(count, sizeof(*list));
        if (!list)
            return ERROR_OUTOFMEMORY;
        UINT actual = GetRawInputDeviceList(list, &count, sizeof(*list));
        if (actual == UINT_MAX) {
            DWORD error = last_error();
            free(list);
            if (error != ERROR_INSUFFICIENT_BUFFER)
                return error;
            continue;
        }

        HDEVINFO set = SetupDiCreateDeviceInfoList(NULL, NULL);
        if (set == INVALID_HANDLE_VALUE) {
            DWORD error = last_error();
            free(list);
            return error;
        }
        capture->collections = calloc(actual ? actual : 1, sizeof(*capture->collections));
        if (!capture->collections) {
            SetupDiDestroyDeviceInfoList(set);
            free(list);
            return ERROR_OUTOFMEMORY;
        }
        for (UINT index = 0; index < actual; ++index) {
            collection *item = &capture->collections[capture->count];
            if (describe(set, list[index], target, item))
                item->index = ++capture->count;
        }
        SetupDiDestroyDeviceInfoList(set);
        free(list);
        return ERROR_SUCCESS;
    }
    return ERROR_RETRY;
}

static void announce(session *capture)
{
    for (unsigned index = 0; index < capture->count; ++index) {
        collection *item = &capture->collections[index];
        if (capture->notify(CAP_COLLECTION, item->index, 0, &item->info, sizeof(item->info))) {
            capture->end.reason = CAP_INTERRUPTED;
            return;
        }
    }
}

static const collection *find_source(const session *capture, HANDLE device)
{
    for (unsigned index = 0; index < capture->count; ++index) {
        const collection *item = &capture->collections[index];
        if (item->info.observable && item->device == device)
            return item;
    }
    return NULL;
}

static uint64_t elapsed(const session *capture)
{
    LARGE_INTEGER now;
    QueryPerformanceCounter(&now);
    return (uint64_t)(now.QuadPart - capture->start.QuadPart) * 1000000u /
           (uint64_t)capture->frequency.QuadPart;
}

static void notify_input(session *capture, const collection *item, const RAWINPUT *input, UINT bytes, uint64_t us)
{
    int stop = 0;
    if (input->header.dwType == RIM_TYPEMOUSE) {
        if (bytes < offsetof(RAWINPUT, data.mouse) + sizeof(input->data.mouse)) {
            ++capture->end.read_errors;
            return;
        }
        const RAWMOUSE *mouse = &input->data.mouse;
        mouse_sample data = { mouse->lLastX, mouse->lLastY, mouse->usFlags, mouse->usButtonFlags,
            (mouse->usButtonFlags & RI_MOUSE_WHEEL) ? (int16_t)mouse->usButtonData : 0,
            (mouse->usButtonFlags & RI_MOUSE_HWHEEL) ? (int16_t)mouse->usButtonData : 0 };
        stop = capture->notify(CAP_MOUSE, item->index, us, &data, sizeof(data));
    } else {
        size_t prefix = offsetof(RAWINPUT, data.hid.bRawData);
        if (bytes < prefix || !input->data.hid.dwSizeHid || !input->data.hid.dwCount ||
            input->data.hid.dwCount > (bytes - prefix) / input->data.hid.dwSizeHid) {
            ++capture->end.read_errors;
            return;
        }
        UINT stride = input->data.hid.dwSizeHid;
        for (UINT index = 0; !stop && index < input->data.hid.dwCount; ++index)
            stop = capture->notify(CAP_HID, item->index, us, input->data.hid.bRawData + index * stride, stride);
    }
    if (stop)
        capture->end.reason = CAP_INTERRUPTED;
}

static void read_input(session *capture, HRAWINPUT handle)
{
    RAWINPUTHEADER header;
    UINT size = sizeof(header);
    if (GetRawInputData(handle, RID_HEADER, &header, &size, sizeof(header)) != sizeof(header))
        return;
    const collection *item = find_source(capture, header.hDevice);
    if (!item || item->info.type != header.dwType)
        return;

    uint64_t us = elapsed(capture);
    size = 0;
    if (GetRawInputData(handle, RID_INPUT, NULL, &size, sizeof(header)) != 0 ||
        size < sizeof(header) || size > 65536) {
        ++capture->end.read_errors;
        return;
    }
    if (size > capture->capacity) {
        BYTE *buffer = realloc(capture->buffer, size);
        if (!buffer) {
            ++capture->end.read_errors;
            return;
        }
        capture->buffer = buffer;
        capture->capacity = size;
    }
    UINT copied = GetRawInputData(handle, RID_INPUT, capture->buffer, &size, sizeof(header));
    if (copied == UINT_MAX || copied < sizeof(header) || copied > capture->capacity) {
        ++capture->end.read_errors;
        return;
    }
    notify_input(capture, item, (const RAWINPUT *)capture->buffer, copied, us);
}

static LRESULT CALLBACK capture_window(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    if (message == WM_NCCREATE) {
        const CREATESTRUCTW *creation = (const CREATESTRUCTW *)lparam;
        SetWindowLongPtrW(window, GWLP_USERDATA, (LONG_PTR)creation->lpCreateParams);
    }
    session *capture = (session *)GetWindowLongPtrW(window, GWLP_USERDATA);
    if (capture && message == WM_INPUT) {
        if (!capture->end.reason)
            read_input(capture, (HRAWINPUT)lparam);
        DefWindowProcW(window, message, wparam, lparam);
        return 0;
    }
    if (capture && !capture->end.reason && message == WM_INPUT_DEVICE_CHANGE && wparam == GIDC_REMOVAL) {
        const collection *item = find_source(capture, (HANDLE)lparam);
        if (item) {
            capture->notify(CAP_REMOVED, item->index, elapsed(capture), NULL, 0);
            capture->end.reason = CAP_DEVICE_REMOVED;
        }
        return 0;
    }
    return DefWindowProcW(window, message, wparam, lparam);
}

static DWORD register_sources(HWND window, session *capture)
{
    DWORD first_error = ERROR_NO_DATA;
    unsigned registered = 0;
    for (unsigned index = 0; index < capture->count; ++index) {
        collection_info *info = &capture->collections[index].info;
        if (!info->observable)
            continue;
        unsigned previous = 0;
        for (; previous < index; ++previous) {
            const collection_info *seen = &capture->collections[previous].info;
            if (seen->observable && seen->page == info->page && seen->usage == info->usage)
                break;
        }
        if (previous < index)
            continue;
        RAWINPUTDEVICE registration = { info->page, info->usage, RIDEV_INPUTSINK | RIDEV_DEVNOTIFY, window };
        DWORD error = RegisterRawInputDevices(&registration, 1, sizeof(registration)) ? ERROR_SUCCESS : last_error();
        if (!error) {
            ++registered;
            continue;
        }
        if (first_error == ERROR_NO_DATA)
            first_error = error;
        for (unsigned match = index; match < capture->count; ++match) {
            collection_info *same = &capture->collections[match].info;
            if (same->page == info->page && same->usage == info->usage) {
                same->registration_error = error;
                same->observable = 0;
            }
        }
    }
    return registered ? ERROR_SUCCESS : first_error;
}

static DWORD record(session *capture, unsigned duration_ms)
{
    if (!capture->count)
        return ERROR_NO_DATA;
    HINSTANCE instance = GetModuleHandleW(NULL);
    const WCHAR class_name[] = L"TrackpadCtlCaptureWindow";
    WNDCLASSW class_info = { .lpfnWndProc = capture_window, .hInstance = instance, .lpszClassName = class_name };
    if (!RegisterClassW(&class_info))
        return last_error();
    HWND window = CreateWindowExW(0, class_name, NULL, 0, 0, 0, 0, 0, HWND_MESSAGE, NULL, instance, capture);
    DWORD error = window ? register_sources(window, capture) : last_error();
    if (error == ERROR_SUCCESS) {
        if (!SetTimer(window, 1, 10, NULL)) {
            error = last_error();
        } else {
            QueryPerformanceFrequency(&capture->frequency);
            QueryPerformanceCounter(&capture->start);
            announce(capture);
            MSG message;
            while (!capture->end.reason) {
                uint64_t us = elapsed(capture);
                if (us >= (uint64_t)duration_ms * 1000u) {
                    capture->end.reason = CAP_DURATION;
                    break;
                }
                if (capture->notify(CAP_POLL, 0, us, NULL, 0)) {
                    capture->end.reason = CAP_INTERRUPTED;
                    break;
                }
                BOOL result = GetMessageW(&message, NULL, 0, 0);
                if (result <= 0) {
                    error = result < 0 ? last_error() : ERROR_CANCELLED;
                    break;
                }
                DispatchMessageW(&message);
            }
            capture->end.elapsed_us = elapsed(capture);
            KillTimer(window, 1);
        }
    }
    if (window)
        DestroyWindow(window);
    UnregisterClassW(class_name, instance);
    return error;
}

TP_API DWORD tp_windows_probe(const WCHAR *id, capture_callback callback)
{
    session capture = { .notify = callback };
    DWORD error = scan(id, &capture);
    if (!error)
        announce(&capture);
    free(capture.collections);
    return error;
}

TP_API DWORD tp_windows_capture(const WCHAR *id, unsigned duration_ms, capture_callback callback, capture_end *end)
{
    session capture = { .notify = callback };
    DWORD error = scan(id, &capture);
    if (!error)
        error = record(&capture, duration_ms);
    *end = capture.end;
    free(capture.buffer);
    free(capture.collections);
    return error;
}
