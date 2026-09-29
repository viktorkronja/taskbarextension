// Explorer integration: "Pin to taskbar extension" / "Unpin from taskbar extension".
//
// Two COM classes, because different menus accept different kinds of extensions:
//
//  * PinHandler (classic IContextMenu handler, registered in HKCU). Explorer's classic menu loads handlers in
//    registry key order, and the key is named after the CLSID, which is chosen to sort right after Windows'
//    "Taskband Pin" handler. That places the item directly below "Pin to taskbar".
//
//  * PinCommand (IExplorerCommand, registered through a sparse app package). The Windows 11 menu, and
//    StartAllBack's Start menu which mirrors it, only show packaged extensions like this one.
//
// Packaged verbs also show up in the classic menu. Explorer adds them after the classic handlers have run,
// so PinHandler records the selection it just built a menu for and PinCommand hides itself for that same
// selection, leaving only the correctly positioned classic item.
//
// Neither class does real work: they launch TaskbarExtension.exe (next to this DLL) with pin/unpin, which
// forwards the request to the running instance.

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <shlwapi.h>
#include <strsafe.h>
#include <new>
#include <string>
#include <vector>

#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "uuid.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "user32.lib")

// {9E1F6C2A-4B7D-4E38-A5C1-7D2B8F3E6A94}: must sort between Taskband Pin {90AA3A4E-...} and Start Menu Pin {a2a9545d-...}.
static const CLSID CLSID_PinHandler = {0x9e1f6c2a, 0x4b7d, 0x4e38, {0xa5, 0xc1, 0x7d, 0x2b, 0x8f, 0x3e, 0x6a, 0x94}};
// {9E1F6C2B-4B7D-4E38-A5C1-7D2B8F3E6A94}: referenced from the package manifest.
static const CLSID CLSID_PinCommand = {0x9e1f6c2b, 0x4b7d, 0x4e38, {0xa5, 0xc1, 0x7d, 0x2b, 0x8f, 0x3e, 0x6a, 0x94}};

static const int IconResource = 101;
static const size_t MaxItems = 32;
static const wchar_t PinText[] = L"Pin to taskbar extension";
static const wchar_t UnpinText[] = L"Unpin from taskbar extension";

static HINSTANCE g_module;
static LONG g_objects;

// The selection the classic handler most recently added its item for (see PinCommand::GetState). Shared
// memory, because Explorer hosts the packaged command in a separate surrogate process (dllhost.exe).
struct ClassicMenuState
{
    volatile LONG64 tick;
    volatile LONG64 hash;
};
static const ULONGLONG ClassicMenuWindowMs = 3000;

static std::wstring ModulePath()
{
    wchar_t path[MAX_PATH];
    GetModuleFileNameW(g_module, path, MAX_PATH);
    return path;
}

static std::wstring ModuleDirectory()
{
    wchar_t path[MAX_PATH];
    GetModuleFileNameW(g_module, path, MAX_PATH);
    PathRemoveFileSpecW(path);
    return path;
}

static bool SamePath(const std::wstring& a, const std::wstring& b)
{
    return CompareStringOrdinal(a.c_str(), static_cast<int>(a.size()), b.c_str(), static_cast<int>(b.size()), TRUE) == CSTR_EQUAL;
}

// Paths currently pinned, one per line, maintained by TaskbarExtension.exe.
static std::vector<std::wstring> ReadPinnedPaths()
{
    std::vector<std::wstring> result;
    PWSTR appData = nullptr;
    if (FAILED(SHGetKnownFolderPath(FOLDERID_RoamingAppData, 0, nullptr, &appData)))
        return result;
    std::wstring file = std::wstring(appData) + L"\\TaskbarExtension\\pinned.txt";
    CoTaskMemFree(appData);

    HANDLE handle = CreateFileW(file.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (handle == INVALID_HANDLE_VALUE)
        return result;
    LARGE_INTEGER size{};
    std::string bytes;
    if (GetFileSizeEx(handle, &size) && size.QuadPart > 0 && size.QuadPart < 4 * 1024 * 1024)
    {
        bytes.resize(static_cast<size_t>(size.QuadPart));
        DWORD read = 0;
        if (!ReadFile(handle, bytes.data(), static_cast<DWORD>(bytes.size()), &read, nullptr))
            read = 0;
        bytes.resize(read);
    }
    CloseHandle(handle);
    if (bytes.empty())
        return result;

    int length = MultiByteToWideChar(CP_UTF8, 0, bytes.data(), static_cast<int>(bytes.size()), nullptr, 0);
    std::wstring text(length, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, bytes.data(), static_cast<int>(bytes.size()), text.data(), length);

    size_t start = 0;
    while (start < text.size())
    {
        size_t end = text.find(L'\n', start);
        if (end == std::wstring::npos)
            end = text.size();
        std::wstring line = text.substr(start, end - start);
        while (!line.empty() && (line.back() == L'\r' || line.back() == L' '))
            line.pop_back();
        if (!line.empty())
            result.push_back(line);
        start = end + 1;
    }
    return result;
}

// Like the real taskbar item: "Unpin" when everything selected is already pinned.
static bool AllPinned(const std::vector<std::wstring>& paths)
{
    if (paths.empty())
        return false;
    auto pinned = ReadPinnedPaths();
    for (const auto& path : paths)
    {
        bool found = false;
        for (const auto& p : pinned)
        {
            if (SamePath(p, path))
            {
                found = true;
                break;
            }
        }
        if (!found)
            return false;
    }
    return true;
}

static std::vector<std::wstring> PathsFromItems(IShellItemArray* items)
{
    std::vector<std::wstring> paths;
    DWORD count = 0;
    if (!items || FAILED(items->GetCount(&count)))
        return paths;
    for (DWORD i = 0; i < count && paths.size() < MaxItems; i++)
    {
        IShellItem* item = nullptr;
        if (FAILED(items->GetItemAt(i, &item)))
            continue;
        PWSTR path = nullptr;
        if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &path)))
        {
            paths.emplace_back(path);
            CoTaskMemFree(path);
        }
        item->Release();
    }
    return paths;
}

static ClassicMenuState* SharedClassicMenuState()
{
    static ClassicMenuState* state = []() -> ClassicMenuState* {
        HANDLE mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(ClassicMenuState),
                                            L"Local\\TaskbarExtension.ClassicMenu");
        if (!mapping)
            return nullptr;
        // Kept mapped for the lifetime of the process.
        return static_cast<ClassicMenuState*>(MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(ClassicMenuState)));
    }();
    return state;
}

static LONG64 HashPaths(const std::vector<std::wstring>& paths)
{
    ULONGLONG hash = 14695981039346656037ull; // FNV-1a, case-insensitive
    for (const auto& path : paths)
    {
        for (wchar_t c : path)
        {
            hash ^= static_cast<ULONGLONG>(reinterpret_cast<ULONG_PTR>(CharUpperW(reinterpret_cast<LPWSTR>(static_cast<ULONG_PTR>(c)))));
            hash *= 1099511628211ull;
        }
        hash ^= 0xFFFF;
        hash *= 1099511628211ull;
    }
    return static_cast<LONG64>(hash);
}

static void RememberClassicMenu(const std::vector<std::wstring>& paths)
{
    if (auto state = SharedClassicMenuState())
    {
        InterlockedExchange64(&state->hash, HashPaths(paths));
        InterlockedExchange64(&state->tick, static_cast<LONG64>(GetTickCount64()));
    }
}

static bool ClassicMenuShowing(const std::vector<std::wstring>& paths)
{
    auto state = SharedClassicMenuState();
    if (!state)
        return false;
    ULONGLONG age = GetTickCount64() - static_cast<ULONGLONG>(InterlockedCompareExchange64(&state->tick, 0, 0));
    return age < ClassicMenuWindowMs && InterlockedCompareExchange64(&state->hash, 0, 0) == HashPaths(paths);
}

static HRESULT RunTaskbarExtension(bool unpin, const std::vector<std::wstring>& paths)
{
    if (paths.empty())
        return E_INVALIDARG;
    std::wstring exe = ModuleDirectory() + L"\\TaskbarExtension.exe";
    std::wstring command = L"\"" + exe + L"\" " + (unpin ? L"unpin" : L"pin");
    for (const auto& path : paths)
    {
        std::wstring arg = path;
        // A trailing backslash would escape the closing quote.
        while (arg.size() > 3 && arg.back() == L'\\')
            arg.pop_back();
        command += L" \"" + arg + L"\"";
    }

    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    PROCESS_INFORMATION process{};
    if (!CreateProcessW(exe.c_str(), command.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &startup, &process))
        return HRESULT_FROM_WIN32(GetLastError());
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    return S_OK;
}

// Menu bitmaps must be 32bpp premultiplied DIBs for proper alpha.
static HBITMAP CreateMenuBitmap()
{
    int size = GetSystemMetricsForDpi(SM_CXSMICON, GetDpiForSystem());
    HICON icon = static_cast<HICON>(LoadImageW(g_module, MAKEINTRESOURCEW(IconResource), IMAGE_ICON, size, size, LR_DEFAULTCOLOR));
    if (!icon)
        return nullptr;

    BITMAPINFO info{};
    info.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    info.bmiHeader.biWidth = size;
    info.bmiHeader.biHeight = -size;
    info.bmiHeader.biPlanes = 1;
    info.bmiHeader.biBitCount = 32;
    info.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    HDC dc = CreateCompatibleDC(nullptr);
    HBITMAP bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (bitmap)
    {
        HGDIOBJ old = SelectObject(dc, bitmap);
        DrawIconEx(dc, 0, 0, icon, size, size, 0, nullptr, DI_NORMAL);
        SelectObject(dc, old);
    }
    DeleteDC(dc);
    DestroyIcon(icon);
    return bitmap;
}

// Shared IUnknown plumbing for a single-interface-plus-extras COM object.
template <typename Derived>
class RefCounted
{
public:
    RefCounted() { InterlockedIncrement(&g_objects); }
    virtual ~RefCounted() { InterlockedDecrement(&g_objects); }

protected:
    ULONG DoAddRef() { return InterlockedIncrement(&m_refs); }

    ULONG DoRelease()
    {
        ULONG refs = InterlockedDecrement(&m_refs);
        if (refs == 0)
            delete static_cast<Derived*>(this);
        return refs;
    }

private:
    LONG m_refs = 1;
};

class PinHandler final : public IShellExtInit, public IContextMenu, public RefCounted<PinHandler>
{
public:
    ~PinHandler() override
    {
        if (m_bitmap)
            DeleteObject(m_bitmap);
    }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv)
            return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IContextMenu)
            *ppv = static_cast<IContextMenu*>(this);
        else if (riid == IID_IShellExtInit)
            *ppv = static_cast<IShellExtInit*>(this);
        else
        {
            *ppv = nullptr;
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return DoAddRef(); }
    IFACEMETHODIMP_(ULONG) Release() override { return DoRelease(); }

    // IShellExtInit
    IFACEMETHODIMP Initialize(PCIDLIST_ABSOLUTE, IDataObject* data, HKEY) override
    {
        m_paths.clear();
        if (!data)
            return E_INVALIDARG;
        IShellItemArray* items = nullptr;
        if (FAILED(SHCreateShellItemArrayFromDataObject(data, IID_PPV_ARGS(&items))))
            return E_FAIL;
        m_paths = PathsFromItems(items);
        items->Release();
        return m_paths.empty() ? E_FAIL : S_OK;
    }

    // IContextMenu
    IFACEMETHODIMP QueryContextMenu(HMENU menu, UINT index, UINT first, UINT last, UINT flags) override
    {
        if ((flags & CMF_DEFAULTONLY) || m_paths.empty() || first > last)
            return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, 0);

        // Hide the packaged copy of this command from this menu (it would sit with the other packaged verbs).
        RememberClassicMenu(m_paths);
        // In case Explorer added it before us, remove it here too.
        for (int i = GetMenuItemCount(menu) - 1; i >= 0; i--)
        {
            wchar_t text[64] = {};
            MENUITEMINFOW existing{};
            existing.cbSize = sizeof(existing);
            existing.fMask = MIIM_STRING;
            existing.dwTypeData = text;
            existing.cch = ARRAYSIZE(text);
            if (GetMenuItemInfoW(menu, i, TRUE, &existing) && (lstrcmpW(text, PinText) == 0 || lstrcmpW(text, UnpinText) == 0))
            {
                DeleteMenu(menu, i, MF_BYPOSITION);
                if (static_cast<UINT>(i) < index)
                    index--;
            }
        }

        m_unpin = AllPinned(m_paths);
        if (!m_bitmap)
            m_bitmap = CreateMenuBitmap();

        MENUITEMINFOW item{};
        item.cbSize = sizeof(item);
        item.fMask = MIIM_STRING | MIIM_ID | MIIM_FTYPE | (m_bitmap ? MIIM_BITMAP : 0);
        item.fType = MFT_STRING;
        item.wID = first;
        item.dwTypeData = const_cast<LPWSTR>(m_unpin ? UnpinText : PinText);
        item.hbmpItem = m_bitmap;
        if (!InsertMenuItemW(menu, index, TRUE, &item))
            return HRESULT_FROM_WIN32(GetLastError());
        return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, 1);
    }

    IFACEMETHODIMP InvokeCommand(CMINVOKECOMMANDINFO* info) override
    {
        if (!info)
            return E_INVALIDARG;
        bool unicode = info->cbSize == sizeof(CMINVOKECOMMANDINFOEX) && (info->fMask & CMIC_MASK_UNICODE);
        if (unicode && !IS_INTRESOURCE(reinterpret_cast<CMINVOKECOMMANDINFOEX*>(info)->lpVerbW))
        {
            if (!SamePath(reinterpret_cast<CMINVOKECOMMANDINFOEX*>(info)->lpVerbW, VerbW()))
                return E_FAIL;
        }
        else if (!IS_INTRESOURCE(info->lpVerb))
        {
            if (lstrcmpiA(info->lpVerb, VerbA()) != 0)
                return E_FAIL;
        }
        else if (LOWORD(info->lpVerb) != 0)
        {
            return E_FAIL;
        }
        return RunTaskbarExtension(m_unpin, m_paths);
    }

    IFACEMETHODIMP GetCommandString(UINT_PTR id, UINT type, UINT*, CHAR* name, UINT cch) override
    {
        if (id != 0)
            return E_INVALIDARG;
        switch (type)
        {
        case GCS_VERBW:
            return StringCchCopyW(reinterpret_cast<LPWSTR>(name), cch, VerbW());
        case GCS_VERBA:
            return StringCchCopyA(name, cch, VerbA());
        case GCS_HELPTEXTW:
            return StringCchCopyW(reinterpret_cast<LPWSTR>(name), cch,
                                  m_unpin ? L"Removes the item from the taskbar extension" : L"Pins the item to the taskbar extension");
        case GCS_VALIDATEW:
        case GCS_VALIDATEA:
            return S_OK;
        default:
            return E_NOTIMPL;
        }
    }

private:
    const wchar_t* VerbW() const { return m_unpin ? L"taskbarextension.unpin" : L"taskbarextension.pin"; }
    const char* VerbA() const { return m_unpin ? "taskbarextension.unpin" : "taskbarextension.pin"; }

    std::vector<std::wstring> m_paths;
    bool m_unpin = false;
    HBITMAP m_bitmap = nullptr;
};

class PinCommand final : public IExplorerCommand, public RefCounted<PinCommand>
{
public:
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv)
            return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IExplorerCommand)
        {
            *ppv = static_cast<IExplorerCommand*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return DoAddRef(); }
    IFACEMETHODIMP_(ULONG) Release() override { return DoRelease(); }

    IFACEMETHODIMP GetTitle(IShellItemArray* items, LPWSTR* name) override
    {
        return SHStrDupW(AllPinned(PathsFromItems(items)) ? UnpinText : PinText, name);
    }

    IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* icon) override
    {
        std::wstring location = ModulePath() + L",-" + std::to_wstring(IconResource);
        return SHStrDupW(location.c_str(), icon);
    }

    IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* tip) override
    {
        *tip = nullptr;
        return E_NOTIMPL;
    }

    IFACEMETHODIMP GetCanonicalName(GUID* guid) override
    {
        *guid = CLSID_PinCommand;
        return S_OK;
    }

    IFACEMETHODIMP GetState(IShellItemArray* items, BOOL, EXPCMDSTATE* state) override
    {
        // Only file-system items (files, folders, shortcuts) can be pinned. In Explorer's classic menu the
        // classic handler already shows a correctly positioned item, so stay out of it there.
        auto paths = PathsFromItems(items);
        *state = paths.empty() || ClassicMenuShowing(paths) ? ECS_HIDDEN : ECS_ENABLED;
        return S_OK;
    }

    IFACEMETHODIMP Invoke(IShellItemArray* items, IBindCtx*) override
    {
        auto paths = PathsFromItems(items);
        return RunTaskbarExtension(AllPinned(paths), paths);
    }

    IFACEMETHODIMP GetFlags(EXPCMDFLAGS* flags) override
    {
        *flags = ECF_DEFAULT;
        return S_OK;
    }

    IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** commands) override
    {
        *commands = nullptr;
        return E_NOTIMPL;
    }
};

template <typename T>
class ClassFactory final : public IClassFactory
{
public:
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv)
            return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IClassFactory)
        {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    // Static instances: lifetime is the module's.
    IFACEMETHODIMP_(ULONG) AddRef() override { return 2; }
    IFACEMETHODIMP_(ULONG) Release() override { return 1; }

    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override
    {
        if (!ppv)
            return E_POINTER;
        *ppv = nullptr;
        if (outer)
            return CLASS_E_NOAGGREGATION;
        auto object = new (std::nothrow) T();
        if (!object)
            return E_OUTOFMEMORY;
        HRESULT hr = object->QueryInterface(riid, ppv);
        object->Release();
        return hr;
    }

    IFACEMETHODIMP LockServer(BOOL lock) override
    {
        if (lock)
            InterlockedIncrement(&g_objects);
        else
            InterlockedDecrement(&g_objects);
        return S_OK;
    }
};

static ClassFactory<PinHandler> g_handlerFactory;
static ClassFactory<PinCommand> g_commandFactory;

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv)
{
    if (clsid == CLSID_PinHandler)
        return g_handlerFactory.QueryInterface(riid, ppv);
    if (clsid == CLSID_PinCommand)
        return g_commandFactory.QueryInterface(riid, ppv);
    return CLASS_E_CLASSNOTAVAILABLE;
}

STDAPI DllCanUnloadNow()
{
    return g_objects == 0 ? S_OK : S_FALSE;
}

BOOL APIENTRY DllMain(HINSTANCE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = module;
        DisableThreadLibraryCalls(module);
    }
    return TRUE;
}
