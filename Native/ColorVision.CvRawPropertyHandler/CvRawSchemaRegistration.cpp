#include <windows.h>
#include <objbase.h>
#include <propsys.h>
#include <strsafe.h>

#include <new>
#include <string>

extern "C" IMAGE_DOS_HEADER __ImageBase;

namespace
{
    // Keep the receipt, lock and revision in sync with the incremental ServiceHost registration.
    constexpr wchar_t ReceiptKey[] = L"SOFTWARE\\ColorVision\\SystemIntegrationUpdates";
    constexpr wchar_t ReceiptName[] = L"CvRawPropertyHandler";
    constexpr DWORD Revision = 1;
    constexpr wchar_t LockFile[] = L".cvraw-install.lock";
    constexpr wchar_t SchemaFile[] = L"ColorVision.CvRaw.propdesc";
    constexpr wchar_t HandlerClsid[] = L"{6A30D11B-E95E-49D3-B47E-C871350A7A49}";
    constexpr wchar_t HandlerBinding[] = L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\PropertySystem\\PropertyHandlers\\.cvraw";
    constexpr wchar_t HandlerServer[] = L"SOFTWARE\\Classes\\CLSID\\{6A30D11B-E95E-49D3-B47E-C871350A7A49}\\InprocServer32";

    class InstallationLock
    {
    public:
        InstallationLock() = default;
        InstallationLock(const InstallationLock&) = delete;
        InstallationLock& operator=(const InstallationLock&) = delete;

        ~InstallationLock()
        {
            if (_file != INVALID_HANDLE_VALUE) CloseHandle(_file);
        }

        HRESULT Acquire(const wchar_t* path) noexcept
        {
            for (int attempt = 0; ; ++attempt)
            {
                _file = CreateFileW(path, GENERIC_WRITE, 0, nullptr, OPEN_ALWAYS, FILE_FLAG_DELETE_ON_CLOSE, nullptr);
                if (_file != INVALID_HANDLE_VALUE) return S_OK;
                const DWORD error = GetLastError();
                if (attempt == 40 || (error != ERROR_SHARING_VIOLATION && error != ERROR_LOCK_VIOLATION))
                    return HRESULT_FROM_WIN32(error);
                Sleep(100);
            }
        }

    private:
        HANDLE _file = INVALID_HANDLE_VALUE;
    };

    HRESULT ReadReceipt(DWORD& revision) noexcept
    {
        revision = 0;
        DWORD bytes = sizeof(revision);
        const LSTATUS status = RegGetValueW(HKEY_LOCAL_MACHINE, ReceiptKey, ReceiptName,
            RRF_RT_REG_DWORD | RRF_SUBKEY_WOW6464KEY | RRF_ZEROONFAILURE, nullptr, &revision, &bytes);
        if (status == ERROR_FILE_NOT_FOUND || status == ERROR_PATH_NOT_FOUND || status == ERROR_UNSUPPORTED_TYPE)
            return S_OK;
        return HRESULT_FROM_WIN32(status);
    }

    HRESULT WriteReceipt() noexcept
    {
        HKEY receipt{};
        LSTATUS status = RegCreateKeyExW(HKEY_LOCAL_MACHINE, ReceiptKey, 0, nullptr, 0, KEY_SET_VALUE | KEY_WOW64_64KEY,
            nullptr, &receipt, nullptr);
        if (status != ERROR_SUCCESS) return HRESULT_FROM_WIN32(status);
        status = RegSetValueExW(receipt, ReceiptName, 0, REG_DWORD, reinterpret_cast<const BYTE*>(&Revision), sizeof(Revision));
        RegCloseKey(receipt);
        return HRESULT_FROM_WIN32(status);
    }

    HRESULT ClearReceipt() noexcept
    {
        HKEY receipt{};
        LSTATUS status = RegOpenKeyExW(HKEY_LOCAL_MACHINE, ReceiptKey, 0, KEY_SET_VALUE | KEY_WOW64_64KEY, &receipt);
        if (status == ERROR_SUCCESS)
        {
            status = RegDeleteValueW(receipt, ReceiptName);
            RegCloseKey(receipt);
        }
        return status == ERROR_FILE_NOT_FOUND || status == ERROR_PATH_NOT_FOUND ? S_OK : HRESULT_FROM_WIN32(status);
    }

    bool EqualsPathOrIdentifier(const wchar_t* left, const wchar_t* right) noexcept
    {
        return CompareStringOrdinal(left, -1, right, -1, TRUE) == CSTR_EQUAL;
    }

    bool HasInstallerAssociation(const wchar_t* modulePath)
    {
        wchar_t handler[ARRAYSIZE(HandlerClsid)];
        DWORD bytes = sizeof(handler);
        constexpr DWORD flags = RRF_RT_REG_SZ | RRF_SUBKEY_WOW6464KEY;
        if (RegGetValueW(HKEY_LOCAL_MACHINE, HandlerBinding, nullptr, flags, nullptr, handler, &bytes) != ERROR_SUCCESS
            || !EqualsPathOrIdentifier(handler, HandlerClsid)) return false;

        std::wstring registeredPath(32768, L'\0');
        bytes = static_cast<DWORD>(registeredPath.size() * sizeof(wchar_t));
        if (RegGetValueW(HKEY_LOCAL_MACHINE, HandlerServer, nullptr, flags, nullptr, registeredPath.data(), &bytes) != ERROR_SUCCESS)
            return false;
        if (EqualsPathOrIdentifier(registeredPath.c_str(), modulePath)) return true;

        // Windows Installer can refer to a component by its short file name.
        std::wstring longRegistered(32768, L'\0');
        std::wstring longModule(32768, L'\0');
        const DWORD registeredLength = GetLongPathNameW(registeredPath.c_str(), longRegistered.data(), static_cast<DWORD>(longRegistered.size()));
        const DWORD moduleLength = GetLongPathNameW(modulePath, longModule.data(), static_cast<DWORD>(longModule.size()));
        return registeredLength && registeredLength < longRegistered.size() && moduleLength && moduleLength < longModule.size()
            && EqualsPathOrIdentifier(longRegistered.c_str(), longModule.c_str());
    }

    HRESULT ApplySchema(const wchar_t* path, bool install) noexcept
    {
        const HRESULT initResult = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        if (FAILED(initResult) && initResult != RPC_E_CHANGED_MODE) return initResult;
        const HRESULT result = install ? PSRegisterPropertySchema(path) : PSUnregisterPropertySchema(path);
        if (SUCCEEDED(initResult)) CoUninitialize();
        return result;
    }

    bool AlreadyProcessed(DWORD revision, bool install) noexcept
    {
        return revision > Revision || (install && revision == Revision);
    }

    HRESULT UpdateSchemaRegistration(bool install, const wchar_t*& step) noexcept
    {
        step = L"read completion receipt";
        DWORD revision{};
        HRESULT result = ReadReceipt(revision);
        if (FAILED(result)) return result;
        if (AlreadyProcessed(revision, install)) return S_OK;

        try
        {
            step = L"resolve component directory";
            std::wstring modulePath(32768, L'\0');
            const DWORD length = GetModuleFileNameW(reinterpret_cast<HMODULE>(&__ImageBase), modulePath.data(),
                static_cast<DWORD>(modulePath.size()));
            if (!length) return HRESULT_FROM_WIN32(GetLastError());
            if (length >= modulePath.size()) return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
            modulePath.resize(length);

            const size_t separator = modulePath.find_last_of(L'\\');
            if (separator == std::wstring::npos) return HRESULT_FROM_WIN32(ERROR_BAD_PATHNAME);
            const std::wstring directory = modulePath.substr(0, separator + 1);

            step = L"acquire component lock";
            InstallationLock lock;
            result = lock.Acquire((directory + LockFile).c_str());
            if (FAILED(result)) return result;

            step = L"read locked completion receipt";
            result = ReadReceipt(revision);
            if (FAILED(result)) return result;
            if (AlreadyProcessed(revision, install)) return S_OK;

            // MSI writes the machine association before SelfRegModules. Without it the service can complete setup later.
            step = L"verify the MSI association";
            if (install && !HasInstallerAssociation(modulePath.c_str())) return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
            step = install ? L"register Windows property schema" : L"unregister Windows property schema";
            result = ApplySchema((directory + SchemaFile).c_str(), install);
            if (result != S_OK) return result;
            step = install ? L"write completion receipt" : L"clear completion receipt";
            if (install) return WriteReceipt();
            return revision == Revision ? ClearReceipt() : S_OK;
        }
        catch (const std::bad_alloc&)
        {
            return E_OUTOFMEMORY;
        }
        catch (...)
        {
            return E_UNEXPECTED;
        }
    }

    void ReportOptionalFailure(const wchar_t* operation, const wchar_t* step, HRESULT result) noexcept
    {
        wchar_t message[256]{};
        StringCchPrintfW(message, ARRAYSIZE(message), L"ColorVision CVRAW %ls could not %ls (HRESULT 0x%08lX).",
            operation, step, static_cast<unsigned long>(result));
        OutputDebugStringW(message);

        // Source lookup falls back to the Application log so MSI can report this without a custom event provider.
        if (HANDLE source = RegisterEventSourceW(nullptr, L"ColorVision"); source != nullptr)
        {
            const wchar_t* strings[]{message};
            ReportEventW(source, EVENTLOG_WARNING_TYPE, 0, 0, nullptr, ARRAYSIZE(strings), 0, strings, nullptr);
            DeregisterEventSource(source);
        }
    }
}

// The installer owns the COM and extension associations. Both setup routes use the same revision receipt.
STDAPI DllRegisterServer()
{
    const wchar_t* step{};
    const HRESULT result = UpdateSchemaRegistration(true, step);
    if (result != S_OK) ReportOptionalFailure(L"setup", step, result);
    return S_OK; // ServiceHost retries without a receipt; the optional extension never blocks the main installer.
}

STDAPI DllUnregisterServer()
{
    const wchar_t* step{};
    const HRESULT result = UpdateSchemaRegistration(false, step);
    if (result != S_OK) ReportOptionalFailure(L"uninstall", step, result);
    return S_OK;
}
