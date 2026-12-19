// Compile the actual installer code in this executable. Never invoke the MSI entry point.
#include "../TrayUpgradeGuard/TrayUpgradeGuard.cpp"

#include <filesystem>
#include <iostream>
#include <stdexcept>

namespace
{
void Require(bool condition, const char* message)
{
    if (!condition)
        throw std::runtime_error(message);
}

// The scanner requires the exact Tray basename. Only run copies of this inert test
// program, in fresh directories beside the test executable. No installed path is read.
struct FixtureImage
{
    std::wstring path;

    explicit FixtureImage(const std::wstring& label, const wchar_t* name = TrayName)
    {
        std::wstring self(PathCapacity, L'\0');
        const DWORD length = GetModuleFileNameW(nullptr, self.data(), PathCapacity);
        Require(length && length < PathCapacity, "Cannot identify test executable");
        self.resize(length);
        const auto directory = std::filesystem::path(self).parent_path() /
            (label + L"-" + std::to_wstring(GetCurrentProcessId()));
        Require(std::filesystem::create_directory(directory), "Test directory already exists");
        path = (directory / name).wstring();
        std::filesystem::copy_file(self, path);
    }

    ~FixtureImage()
    {
        DeleteFileW(path.c_str());
        RemoveDirectoryW(std::filesystem::path(path).parent_path().c_str());
    }
};

NativeHandle OpenTestServer(HANDLE target)
{
    FILETIME created{}, exited{}, kernel{}, user{};
    Require(GetProcessTimes(target, &created, &exited, &kernel, &user), "Cannot read test process start time");
    const auto birth = (static_cast<ULONGLONG>(created.dwHighDateTime) << 32) | created.dwLowDateTime;
    const auto name = L"\\\\.\\pipe\\CDPIUI.TrayUpgrade.v2." + std::to_wstring(GetProcessId(target)) +
        L"." + std::to_wstring(birth);
    NativeHandle server(CreateNamedPipeW(name.c_str(), PIPE_ACCESS_INBOUND | FILE_FLAG_FIRST_PIPE_INSTANCE,
        PIPE_TYPE_BYTE | PIPE_NOWAIT | PIPE_REJECT_REMOTE_CLIENTS, 1, 0, 64, 0, nullptr));
    Require(server.get() != INVALID_HANDLE_VALUE, "Cannot create local test pipe");
    return server;
}

// Even if the parent fails, each child exits on its own deadline.
int RunChild(const std::wstring& label, bool cooperative)
{
    NativeHandle ready(OpenEventW(EVENT_MODIFY_STATE, FALSE, (label + L".ready").c_str()));
    NativeHandle done(OpenEventW(SYNCHRONIZE, FALSE, (label + L".done").c_str()));
    Require(ready && done, "Cannot open test events");
    auto server = cooperative ? OpenTestServer(GetCurrentProcess()) : NativeHandle{};
    Require(SetEvent(ready.get()) != FALSE, "Cannot signal test readiness");
    const auto deadline = GetTickCount64() + 30000;
    while (GetTickCount64() < deadline)
    {
        if (WaitForSingleObject(done.get(), 15) == WAIT_OBJECT_0)
            return 0;
        DWORD bytes = 0;
        if (!server || !PeekNamedPipe(server.get(), nullptr, 0, nullptr, &bytes, nullptr) || !bytes)
            continue;
        BYTE command[2]{};
        DWORD read = 0;
        Require(ReadFile(server.get(), command, sizeof command, &read, nullptr) &&
            read == 1 && command[0] == 1, "Unexpected upgrade exit command");
        Sleep(100); // A successful write must not count as a process exit.
        return 0;
    }
    return 2;
}

struct Child
{
    NativeHandle process;
    NativeHandle done;

    explicit Child(const FixtureImage& image, bool cooperative = false)
    {
        static unsigned serial = 0;
        const auto label = L"Local\\CDPIUI.GuardTest." + std::to_wstring(GetCurrentProcessId()) +
            L"." + std::to_wstring(++serial);
        NativeHandle ready(CreateEventW(nullptr, TRUE, FALSE, (label + L".ready").c_str()));
        Require(ready && GetLastError() != ERROR_ALREADY_EXISTS, "Cannot reserve ready event");
        done.reset(CreateEventW(nullptr, TRUE, FALSE, (label + L".done").c_str()));
        Require(done && GetLastError() != ERROR_ALREADY_EXISTS, "Cannot reserve release event");

        auto command = L"\"" + image.path + L"\" " + label + (cooperative ? L" listen" : L" wait");
        STARTUPINFOW startup{};
        startup.cb = sizeof startup;
        PROCESS_INFORMATION info{};
        Require(CreateProcessW(image.path.c_str(), command.data(), nullptr, nullptr, FALSE,
            CREATE_NO_WINDOW, nullptr, nullptr, &startup, &info) != FALSE, "Cannot start test process");
        process.reset(info.hProcess);
        CloseHandle(info.hThread);
        Require(WaitForSingleObject(ready.get(), 5000) == WAIT_OBJECT_0, "Test process did not become ready");
    }

    ~Child()
    {
        SetEvent(done.get());
        WaitForSingleObject(process.get(), 5000);
    }
};

void TestIdentityAndLegacyExit(const FixtureImage& image)
{
    FixtureImage other(L"unrelated");
    Child prior(image);
    Require(ClosePriorTray(other.path) == TrayState::Closed, "Selected a different image with the same basename");
    Require(ClosePriorTray(image.path + L".bad") == TrayState::Unknown, "Accepted an invalid key path");
    const auto registered = RegisteredImagePath(image.path);
    NativeHandle found;
    Require(FindProcess(TrayName, registered, found) == TrayState::Running &&
        GetProcessId(found.get()) == GetProcessId(prior.process.get()), "Did not pin the expected test process");
    {
        Child duplicate(image);
        Require(ClosePriorTray(image.path) == TrayState::Unknown, "Selected one of two matching processes");
    }
    {
        auto wrongServer = OpenTestServer(found.get());
        Require(!RequestExit(found.get()), "Accepted a pipe hosted by a different process");
    }
    Require(ClosePriorTray(image.path) == TrayState::Running &&
        WaitForSingleObject(found.get(), 0) == WAIT_TIMEOUT, "Allowed replacement of a running legacy Tray");
    std::cout << "Passed process identity, duplicate, wrong server and legacy refusal checks.\n";
}

void TestOrphanGui(const FixtureImage& tray)
{
    FixtureImage gui(L"gui", L"CDPIUI.exe");
    FixtureImage other(L"otherGui", L"CDPIUI.exe");
    Child orphan(gui);
    Require(ClosePriorApplication(tray.path, other.path) == TrayState::Closed,
        "An unrelated GUI blocked the upgrade");
    Require(ClosePriorApplication(tray.path, gui.path) == TrayState::Running,
        "A running GUI without a Tray did not block the upgrade");
    Require(WaitForSingleObject(orphan.process.get(), 0) == WAIT_TIMEOUT,
        "Setup stopped a disconnected GUI");
    Require(ClosePriorApplication(tray.path, tray.path) == TrayState::Unknown,
        "Accepted a bad GUI registration");
    std::cout << "Passed standalone GUI refusal and unrelated GUI checks.\n";
}

void TestCooperativeExit(const FixtureImage& image)
{
    Child prior(image, true);
    DWORD session = 0;
    Require(ProcessIdToSessionId(GetCurrentProcessId(), &session) != FALSE, "Cannot determine test session");
    if (session == 0)
    {
        Require(!RequestExit(prior.process.get()), "Accepted a request from session zero");
        std::cout << "Passed session zero refusal. Cooperative exit requires an interactive session.\n";
        return;
    }
    Require(ClosePriorTray(image.path) == TrayState::Closed, "Cooperative exit did not complete");
    DWORD code = 0;
    Require(WaitForSingleObject(prior.process.get(), 0) == WAIT_OBJECT_0 &&
        GetExitCodeProcess(prior.process.get(), &code) && code == 0, "Allowed replacement before successful exit");
    std::cout << "Passed addressed pipe request, process exit and rescan checks.\n";
}
}

int wmain(int argc, wchar_t** argv)
{
    try
    {
        if (argc == 3)
            return RunChild(argv[1], std::wstring_view(argv[2]) == L"listen");
        Require(argc == 1, "Run this test without arguments");
        FixtureImage image(L"previous");
        Require(ClosePriorTray(image.path) == TrayState::Closed, "Rejected an idle installation");
        TestIdentityAndLegacyExit(image);
        TestCooperativeExit(image);
        TestOrphanGui(image);
        return 0;
    }
    catch (const std::exception& error)
    {
        std::cerr << "Tray upgrade guard test failed. " << error.what() << '\n';
        return 1;
    }
}
