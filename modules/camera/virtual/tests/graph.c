// Run only in a clean, disposable x64 Wine prefix. This test publishes the
// locally built DLL in the prefix and removes only its own keys.
// x86_64-w64-mingw32-gcc graph.c -o graph.exe -lstrmiids -lole32 -luuid -loleaut32 -ladvapi32
// Place stools_camera_source.dll in the working directory. Set
// STOOLS_DISPOSABLE_WINE=1 in the isolated test environment.
#define COBJMACROS
#define _WIN32_WINNT 0x0A00
#include <windows.h>
#include <dshow.h>
#include <qedit.h>
#include <stdio.h>
#define ID L"{5C51CEB0-AA65-485B-9799-36E72BD33602}"
#define ROOT L"Software\\Classes\\CLSID\\"
#define CLASS ROOT ID
#define DEVICE L"CLSID\\{860BB310-5D01-11D0-BD3B-00A0C911CE86}\\Instance\\" ID
#define INSTANCE L"Software\\Classes\\" DEVICE
#define OK(call)                                                                                             \
    do {                                                                                                     \
        HRESULT hr = (call);                                                                                 \
        if (FAILED(hr)) {                                                                                    \
            fprintf(stderr, "%s: %08lx\n", #call, hr);                                                       \
            exit(1);                                                                                         \
        }                                                                                                    \
    } while (0)
#define CHECK(expr)                                                                                          \
    do {                                                                                                     \
        if (!(expr)) {                                                                                       \
            fprintf(stderr, "%d: %s (%lu)\n", __LINE__, #expr, GetLastError());                              \
            exit(1);                                                                                         \
        }                                                                                                    \
    } while (0)
// Wine does not project user CLSIDs onto HKCR. Publish the temporary
// in-prefix mirror for the Wine class enumerator only.
static struct {
    HKEY hive;
    LPCWSTR path;
} created[6];
static int keys, cleanup_failed;
static void cleanup(void) {
    while (keys > 0) {
        --keys;
        if (RegDeleteKeyW(created[keys].hive, created[keys].path)) {
            fprintf(stderr, "Registry cleanup failed\n");
            cleanup_failed = 1;
        }
    }
}
static HKEY create_at(HKEY hive, LPCWSTR path) {
    CHECK(keys < 6);
    HKEY key;
    DWORD disp;
    CHECK(!RegCreateKeyExW(hive, path, 0, NULL, REG_OPTION_VOLATILE, KEY_WRITE, NULL, &key, &disp));
    CHECK(disp == REG_CREATED_NEW_KEY);
    created[keys].hive = hive;
    created[keys++].path = path;
    return key;
}
static HKEY create(LPCWSTR path) { return create_at(HKEY_CURRENT_USER, path); }
static void put(HKEY key, LPCWSTR name, LPCWSTR value) {
    CHECK(!RegSetValueExW(key, name, 0, REG_SZ, (const BYTE *)value, (lstrlenW(value) + 1) * 2));
}
static WCHAR pipe_name[128];
static DWORD WINAPI producer(void *handle) {
    HANDLE pipe = handle;
    if (!ConnectNamedPipe(pipe, NULL) && GetLastError() != ERROR_PIPE_CONNECTED)
        return 1;
    unsigned len = 2560 * 1440 * 3 / 2;
    BYTE *bytes = malloc(len);
    if (!bytes) return 1;
    memset(bytes, 82, 2560 * 1440);
    memset(bytes + 2560 * 1440, 128, len - 2560 * 1440);
    int sent = 0;
    for (; sent < 5; sent++) {
        BYTE req;
        DWORD n;
        if (!ReadFile(pipe, &req, 1, &n, NULL) || n != 1 || req != 3 ||
            !WriteFile(pipe, bytes, len, &n, NULL) || n != len)
            break;
    }
    FlushFileBuffers(pipe);
    CloseHandle(pipe);
    free(bytes);
    return sent == 5 ? 0 : 1;
}
static IPin *find(IBaseFilter *f, PIN_DIRECTION dir) {
    IEnumPins *pins;
    IPin *pin;
    PIN_DIRECTION d;
    OK(IBaseFilter_EnumPins(f, &pins));
    while (IEnumPins_Next(pins, 1, &pin, NULL) == S_OK) {
        OK(IPin_QueryDirection(pin, &d));
        if (dir == d) {
            IEnumPins_Release(pins);
            return pin;
        }
        IPin_Release(pin);
    }
    exit(2);
}
int main(void) {
    static const GUID CLSID_NullRenderer = {
        0xc1f400a4, 0x3f08, 0x11d3, {0x9f, 0x0b, 0x00, 0x60, 0x08, 0x03, 0x9e, 0x37}};
    setvbuf(stdout, NULL, _IONBF, 0);
    CHECK(GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "wine_get_version"));
    WCHAR consent[2];
    CHECK(GetEnvironmentVariableW(L"STOOLS_DISPOSABLE_WINE", consent, 2) == 1 && consent[0] == L'1');
    atexit(cleanup);
    OK(CoInitializeEx(NULL, COINIT_MULTITHREADED));

    WCHAR path[MAX_PATH];
    DWORD n = GetFullPathNameW(L"stools_camera_source.dll", MAX_PATH, path, NULL);
    CHECK(n && n < MAX_PATH && GetFileAttributesW(path) != INVALID_FILE_ATTRIBUTES);
    HKEY key = create(CLASS);
    struct {
        GUID id;
        DWORD pid, sid, mode;
    } frame = {0};
    OK(CoCreateGuid(&frame.id));
    frame.pid = GetCurrentProcessId();
    frame.mode = 4;
    CHECK(ProcessIdToSessionId(frame.pid, &frame.sid));
    printf("session=%lu pid=%lu\n", frame.sid, frame.pid);
    WCHAR guid[39];
    StringFromGUID2(&frame.id, guid, 39);
    lstrcpyW(pipe_name, L"\\\\.\\pipe\\sTools.Direct.");
    for (int i = 1; i < 37; i++)
        if (guid[i] != L'-') {
            WCHAR c[2] = {guid[i], 0};
            lstrcatW(pipe_name, c);
        }
    HANDLE pipe = CreateNamedPipeW(pipe_name, PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE,
                                   PIPE_TYPE_BYTE | PIPE_REJECT_REMOTE_CLIENTS, 1, 1 << 20, 16, 0, NULL);
    CHECK(pipe != INVALID_HANDLE_VALUE);
    HANDLE server = CreateThread(NULL, 0, producer, pipe, 0, NULL);
    CHECK(server);
    CHECK(!RegSetValueExW(key, L"Session", 0, REG_BINARY, (BYTE *)&frame, sizeof(frame)));
    RegCloseKey(key);
    key = create(CLASS L"\\InprocServer32");
    put(key, NULL, path);
    put(key, L"ThreadingModel", L"Both");
    RegCloseKey(key);
    key = create(INSTANCE);
    put(key, L"CLSID", ID);
    put(key, L"FriendlyName", L"sTools Camera (DirectShow)");
    RegCloseKey(key);
    key = create_at(HKEY_CLASSES_ROOT, L"CLSID\\" ID);
    RegCloseKey(key);
    key = create_at(HKEY_CLASSES_ROOT, L"CLSID\\" ID L"\\InprocServer32");
    put(key, NULL, path);
    put(key, L"ThreadingModel", L"Both");
    RegCloseKey(key);
    key = create_at(HKEY_CLASSES_ROOT, DEVICE);
    put(key, L"CLSID", ID);
    put(key, L"FriendlyName", L"sTools Camera (DirectShow)");
    RegCloseKey(key);
    ICreateDevEnum *dev;
    IEnumMoniker *list = NULL;
    IMoniker *m;
    OK(CoCreateInstance(&CLSID_SystemDeviceEnum, NULL, CLSCTX_INPROC_SERVER, &IID_ICreateDevEnum,
                        (void **)&dev));
    OK(ICreateDevEnum_CreateClassEnumerator(dev, &CLSID_VideoInputDeviceCategory, &list, 0));
    CHECK(list);
    IBaseFilter *src = NULL;
    while (IEnumMoniker_Next(list, 1, &m, NULL) == S_OK) {
        IPropertyBag *bag;
        VARIANT v;
        VariantInit(&v);
        OK(IMoniker_BindToStorage(m, NULL, NULL, &IID_IPropertyBag, (void **)&bag));
        if (SUCCEEDED(IPropertyBag_Read(bag, L"CLSID", &v, NULL)) && v.vt == VT_BSTR &&
            !lstrcmpiW(V_BSTR(&v), ID)) {
            OK(IMoniker_BindToObject(m, NULL, NULL, &IID_IBaseFilter, (void **)&src));
        }
        VariantClear(&v);
        IPropertyBag_Release(bag);
        IMoniker_Release(m);
        if (src)
            break;
    }
    CHECK(src);
    puts("enumerated + bound");
    IEnumMoniker_Release(list);
    ICreateDevEnum_Release(dev);
    IGraphBuilder *g;
    IBaseFilter *grab, *sink;
    ISampleGrabber *sg;
    IMediaControl *control;
    OK(CoCreateInstance(&CLSID_FilterGraph, NULL, CLSCTX_INPROC_SERVER, &IID_IGraphBuilder, (void **)&g));
    OK(CoCreateInstance(&CLSID_SampleGrabber, NULL, CLSCTX_INPROC_SERVER, &IID_IBaseFilter, (void **)&grab));
    OK(CoCreateInstance(&CLSID_NullRenderer, NULL, CLSCTX_INPROC_SERVER, &IID_IBaseFilter, (void **)&sink));
    OK(IBaseFilter_QueryInterface(grab, &IID_ISampleGrabber, (void **)&sg));
    OK(ISampleGrabber_SetBufferSamples(sg, TRUE));
    OK(IGraphBuilder_AddFilter(g, src, L"in"));
    OK(IGraphBuilder_AddFilter(g, grab, L"tap"));
    OK(IGraphBuilder_AddFilter(g, sink, L"out"));
    IPin *a = find(src, PINDIR_OUTPUT), *b = find(grab, PINDIR_INPUT), *c = find(grab, PINDIR_OUTPUT),
         *d = find(sink, PINDIR_INPUT);
    IAMStreamConfig *config;
    OK(IPin_QueryInterface(a, &IID_IAMStreamConfig, (void **)&config));
    int count, size;
    OK(IAMStreamConfig_GetNumberOfCapabilities(config, &count, &size));
    CHECK(count == 3 && size == sizeof(VIDEO_STREAM_CONFIG_CAPS));
    AM_MEDIA_TYPE *type;
    VIDEO_STREAM_CONFIG_CAPS caps;
    CHECK(IAMStreamConfig_GetStreamCaps(config, 0, &type, (BYTE *)&caps) == S_OK && type);
    CHECK(caps.InputSize.cx == 2560 && caps.InputSize.cy == 1440 && caps.MinFrameInterval == 333333);
    VIDEOINFOHEADER *header = (VIDEOINFOHEADER *)type->pbFormat;
    header->bmiHeader.biWidth++;
    CHECK(IPin_QueryAccept(a, type) == S_FALSE && FAILED(IAMStreamConfig_SetFormat(config, type)));
    header->bmiHeader.biWidth--;
    header->bmiHeader.biSizeImage--;
    CHECK(IPin_QueryAccept(a, type) == S_FALSE);
    header->bmiHeader.biSizeImage++;
    OK(IAMStreamConfig_SetFormat(config, type));
    AM_MEDIA_TYPE *alt = NULL;
    CHECK(IAMStreamConfig_GetStreamCaps(config, 1, &alt, (BYTE *)&caps) == S_OK && alt);
    CHECK(IPin_QueryAccept(a, alt) == S_FALSE);
    CoTaskMemFree(alt->pbFormat);
    CoTaskMemFree(alt);
    CHECK(IAMStreamConfig_GetStreamCaps(config, count, &alt, (BYTE *)&caps) == S_FALSE && !alt);
    CHECK(IAMStreamConfig_GetStreamCaps(config, -1, &alt, (BYTE *)&caps) == E_INVALIDARG && !alt);
    IEnumMediaTypes *types;
    OK(IPin_EnumMediaTypes(a, &types));
    CHECK(IEnumMediaTypes_Skip(types, 1) == S_OK && IEnumMediaTypes_Skip(types, 1) == S_FALSE);
    IEnumMediaTypes_Release(types);
    IEnumPins *pins;
    OK(IBaseFilter_EnumPins(src, &pins));
    CHECK(IEnumPins_Skip(pins, 2) == S_FALSE);
    IEnumPins_Release(pins);
    CHECK(IPin_Disconnect(a) == S_FALSE);
    CoTaskMemFree(type->pbFormat);
    CoTaskMemFree(type);
    IAMStreamConfig_Release(config);
    OK(IGraphBuilder_ConnectDirect(g, a, b, NULL));
    OK(IGraphBuilder_ConnectDirect(g, c, d, NULL));
    puts("connected");
    OK(IGraphBuilder_QueryInterface(g, &IID_IMediaControl, (void **)&control));
    OK(IMediaControl_Run(control));
    puts("running");
    LONG length = 2560 * 1440 * 3 / 2;
    BYTE *pixels = malloc(length);
    CHECK(pixels);
    int color = 0, black = 0;
    for (int i = 0; i < 100; i++) {
        Sleep(15);
        HRESULT hr = ISampleGrabber_GetCurrentBuffer(sg, &length, (LONG *)pixels);
        if (FAILED(hr)) {
            if (i % 25 == 0)
                printf("get=%08lx\n", hr);
            continue;
        }
        CHECK(length == 2560 * 1440 * 3 / 2);
        CHECK(pixels[length - 1] == 128);
        if (pixels[0] == 82) {
            CHECK(!black);
            color++;
        } else {
            CHECK(pixels[0] == 16);
            if (color)
                black++;
        }
        if (color && black > 4)
            break;
    }
    printf("color=%d black=%d\n", color, black);
    OK(IMediaControl_Stop(control));
    OK(IMediaControl_Run(control));
    Sleep(100);
    OK(IMediaControl_Stop(control));
    puts("restart and stop");
    CHECK(WaitForSingleObject(server, 3000) == WAIT_OBJECT_0);
    DWORD result;
    CHECK(GetExitCodeThread(server, &result) && result == 0);
    CloseHandle(server);
    free(pixels);
    IPin_Release(a);
    IPin_Release(b);
    IPin_Release(c);
    IPin_Release(d);
    ISampleGrabber_Release(sg);
    IMediaControl_Release(control);
    IGraphBuilder_Release(g);
    IBaseFilter_Release(src);
    IBaseFilter_Release(grab);
    IBaseFilter_Release(sink);
    CoUninitialize();
    cleanup();
    CHECK(!cleanup_failed && black > 0 && color > 0);
    return 0;
}
