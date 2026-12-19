#include <windows.h>
#include <msi.h>
#include <msiquery.h>
#include <tlhelp32.h>

#include <iterator>
#include <memory>
#include <string>
#include <string_view>
#include <utility>

namespace
{
constexpr auto TrayName = L"CDPIUI_TrayIcon.exe";
constexpr auto GuiName = L"CDPIUI.exe";
constexpr auto GuiComponent = L"{41978266-6791-54CF-9DF9-F59F40971A31}";
constexpr auto UpgradeCode = L"{AB14590E-0D10-416F-9A0E-07E63074B603}";
constexpr auto TrayComponent = L"{D7BDD049-C3FC-5C17-A81B-B74B79C276A8}";
constexpr DWORD PathCapacity = 32768;

struct CloseNativeHandle
{
    void operator()(HANDLE handle) const noexcept
    {
        if (handle != INVALID_HANDLE_VALUE)
            CloseHandle(handle);
    }
};

using NativeHandle = std::unique_ptr<void, CloseNativeHandle>;

enum class TrayState
{
    Closed,
    Running,
    Unknown,
};

bool SameText(std::wstring_view first, std::wstring_view second)
{
    return CompareStringOrdinal(first.data(), static_cast<int>(first.size()),
        second.data(), static_cast<int>(second.size()), TRUE) == CSTR_EQUAL;
}

bool IsKnownRelatedProduct(const wchar_t* productCode)
{
    wchar_t related[39] = {};
    for (DWORD index = 0;
         MsiEnumRelatedProductsW(UpgradeCode, 0, index, related) == ERROR_SUCCESS;
         ++index)
    {
        if (SameText(related, productCode))
            return true;
    }
    return false;
}

std::wstring PriorComponentPath(MSIHANDLE install, const wchar_t* component)
{
    wchar_t product[39] = {};
    DWORD productLength = static_cast<DWORD>(std::size(product));
    if (MsiGetPropertyW(install, L"WIX_UPGRADE_DETECTED", product, &productLength) != ERROR_SUCCESS ||
        productLength != 38 || !IsKnownRelatedProduct(product))
        return {};

    std::wstring path(PathCapacity, L'\0');
    DWORD pathLength = PathCapacity;
    if (MsiGetComponentPathExW(product, component, nullptr, MSIINSTALLCONTEXT_MACHINE,
        path.data(), &pathLength) != INSTALLSTATE_LOCAL || pathLength >= PathCapacity)
        return {};

    path.resize(pathLength);
    return path;
}

std::wstring RegisteredImagePath(const std::wstring& path)
{
    if (path.size() < 4 || path[1] != L':' || path[2] != L'\\' ||
        GetDriveTypeW(path.substr(0, 3).c_str()) != DRIVE_FIXED)
        return {};

    for (auto separator = path.find(L'\\', 3); separator != std::wstring::npos;
         separator = path.find(L'\\', separator + 1))
    {
        DWORD attributes = GetFileAttributesW(path.substr(0, separator).c_str());
        if (attributes == INVALID_FILE_ATTRIBUTES || (attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            return {};
    }

    NativeHandle handle(CreateFileW(path.c_str(), FILE_READ_ATTRIBUTES,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
    BY_HANDLE_FILE_INFORMATION info = {};
    if (handle.get() == INVALID_HANDLE_VALUE ||
        !GetFileInformationByHandle(handle.get(), &info) ||
        (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) != 0)
        return {};

    std::wstring nativePath(PathCapacity, L'\0');
    DWORD length = GetFinalPathNameByHandleW(handle.get(), nativePath.data(), PathCapacity,
        FILE_NAME_NORMALIZED | VOLUME_NAME_NT);
    if (length == 0 || length >= PathCapacity)
        return {};

    nativePath.resize(length);
    return nativePath;
}

// Keep the handle open through the acknowledgement. A reused PID is not an exit signal.
TrayState FindProcess(const wchar_t* name, const std::wstring& registeredImage, NativeHandle& found)
{
    NativeHandle snapshot(CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0));
    if (snapshot.get() == INVALID_HANDLE_VALUE)
        return TrayState::Unknown;

    PROCESSENTRY32W entry = {};
    entry.dwSize = sizeof(entry);
    if (!Process32FirstW(snapshot.get(), &entry))
        return TrayState::Unknown;

    std::wstring image(PathCapacity, L'\0');
    do
    {
        if (!SameText(entry.szExeFile, name))
            continue;

        NativeHandle process(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, entry.th32ProcessID));
        if (!process)
        {
            if (GetLastError() == ERROR_INVALID_PARAMETER) // Exited after the snapshot.
                continue;
            return TrayState::Unknown;
        }

        DWORD length = PathCapacity;
        if (!QueryFullProcessImageNameW(process.get(), PROCESS_NAME_NATIVE, image.data(), &length))
            return TrayState::Unknown;
        if (!SameText(std::wstring_view(image.data(), length), registeredImage))
            continue;
        if (found) // Never choose between multiple instances.
            return TrayState::Unknown;
        found = std::move(process);
    } while (Process32NextW(snapshot.get(), &entry));

    if (GetLastError() != ERROR_NO_MORE_FILES)
        return TrayState::Unknown;
    return found ? TrayState::Running : TrayState::Closed;
}

bool SameSession(DWORD pid)
{
    // Windows Installer can host the action in session zero while impersonating the installer user.
    HANDLE token = nullptr;
    if (!OpenThreadToken(GetCurrentThread(), TOKEN_QUERY, TRUE, &token) &&
        (GetLastError() != ERROR_NO_TOKEN || !OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)))
        return false;
    NativeHandle effectiveToken(token);
    DWORD caller = 0, target = 0, size = 0;
    return GetTokenInformation(token, TokenSessionId, &caller, sizeof(caller), &size) &&
        caller != 0 && ProcessIdToSessionId(pid, &target) && target == caller;
}

bool RequestExit(HANDLE process)
{
    DWORD pid = GetProcessId(process);
    FILETIME created = {}, exited = {}, kernel = {}, user = {};
    if (!pid || !SameSession(pid) || !GetProcessTimes(process, &created, &exited, &kernel, &user))
        return false;

    const auto birth = (static_cast<ULONGLONG>(created.dwHighDateTime) << 32) | created.dwLowDateTime;
    const auto name = L"\\\\.\\pipe\\CDPIUI.TrayUpgrade.v2." + std::to_wstring(pid) + L"." + std::to_wstring(birth);
    NativeHandle pipe(CreateFileW(name.c_str(), GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
        SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr));
    ULONG server = 0;
    if (pipe.get() == INVALID_HANDLE_VALUE || !GetNamedPipeServerProcessId(pipe.get(), &server) ||
        server != pid || WaitForSingleObject(process, 0) != WAIT_TIMEOUT)
        return false;

    const BYTE request = 1;
    DWORD sent = 0;
    return WriteFile(pipe.get(), &request, sizeof(request), &sent, nullptr) && sent == sizeof(request);
}

TrayState ClosePriorTray(const std::wstring& path)
{
    const auto separator = path.find_last_of(L'\\');
    if (separator == std::wstring::npos || !SameText(std::wstring_view(path).substr(separator + 1), TrayName))
        return TrayState::Unknown;

    const auto image = RegisteredImagePath(path);
    if (image.empty())
        return TrayState::Unknown;

    NativeHandle prior;
    const auto state = FindProcess(TrayName, image, prior);
    if (state != TrayState::Running)
        return state;

    // A legacy in-app update may already be exiting. Never use the global uninstall event.
    const DWORD timeout = RequestExit(prior.get()) ? 20000 : 5000;
    const DWORD result = WaitForSingleObject(prior.get(), timeout);
    if (result != WAIT_OBJECT_0)
        return result == WAIT_TIMEOUT ? TrayState::Running : TrayState::Unknown;

    NativeHandle replacement;
    return FindProcess(TrayName, image, replacement);
}

TrayState ClosePriorApplication(const std::wstring& trayPath, const std::wstring& guiPath)
{
    const auto separator = guiPath.find_last_of(L'\\');
    if (separator == std::wstring::npos || !SameText(std::wstring_view(guiPath).substr(separator + 1), GuiName))
        return TrayState::Unknown;

    const auto guiImage = RegisteredImagePath(guiPath);
    if (guiImage.empty())
        return TrayState::Unknown;

    const auto trayState = ClosePriorTray(trayPath);
    if (trayState != TrayState::Closed)
        return trayState;

    // A disconnected pipe does not establish that the GUI exited. Never signal a standalone GUI.
    NativeHandle gui;
    const auto state = FindProcess(GuiName, guiImage, gui);
    if (state != TrayState::Running)
        return state;
    const DWORD result = WaitForSingleObject(gui.get(), 3000);
    if (result != WAIT_OBJECT_0)
        return result == WAIT_TIMEOUT ? TrayState::Running : TrayState::Unknown;

    NativeHandle replacement;
    const auto finalGuiState = FindProcess(GuiName, guiImage, replacement);
    if (finalGuiState != TrayState::Closed)
        return finalGuiState;

    const auto trayImage = RegisteredImagePath(trayPath);
    return trayImage.empty() ? TrayState::Unknown : FindProcess(TrayName, trayImage, replacement);
}

UINT ReportBlocked(MSIHANDLE install, TrayState state)
{
    PMSIHANDLE record = MsiCreateRecord(0);
    const auto message = state == TrayState::Running
        ? L"Save your work and close all CDPI UI windows. If the Tray is still running, choose Exit from its menu. Then run Setup again."
        : L"Setup cannot verify the previous CDPI UI installation. Check the installed files and repair the previous version before retrying.";
    if (record && MsiRecordSetStringW(record, 0, message) == ERROR_SUCCESS)
        MsiProcessMessage(install, static_cast<INSTALLMESSAGE>(INSTALLMESSAGE_ERROR | MB_OK), record);

    return ERROR_INSTALL_FAILURE;
}
}

extern "C" __declspec(dllexport) UINT __stdcall CheckPriorTray(MSIHANDLE install)
{
    try
    {
        const auto state = ClosePriorApplication(PriorComponentPath(install, TrayComponent),
            PriorComponentPath(install, GuiComponent));
        return state == TrayState::Closed ? ERROR_SUCCESS : ReportBlocked(install, state);
    }
    catch (...)
    {
        return ReportBlocked(install, TrayState::Unknown);
    }
}
