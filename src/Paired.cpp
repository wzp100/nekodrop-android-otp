#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <Windows.h>
#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Devices.Bluetooth.h>
#include <winrt/Windows.Devices.Enumeration.h>
#include <map>
#include <memory>
#include <string>

using namespace winrt;
using namespace Windows::Devices::Bluetooth;
using namespace Windows::Devices::Enumeration;

struct Apartment {
    Apartment() { init_apartment(); }
    ~Apartment() { uninit_apartment(); }
};

template<typename T>
T prop(DeviceInformation const& device, hstring const& key, T fallback = {}) {
    auto p = device.Properties();
    return p.HasKey(key) ? unbox_value_or<T>(p.Lookup(key), fallback) : fallback;
}

int battery(DeviceInformation const& d) {
    const hstring key = L"System.Devices.BatteryLife";
    int n = prop<uint8_t>(d, key, 255);
    if (n > 100) n = prop<int32_t>(d, key, -1);
    if (n < 0) n = static_cast<int>(prop<uint32_t>(d, key, 255));
    return n >= 0 && n <= 100 ? n : -1;
}

using Report = void (*)(void*, const wchar_t*, const wchar_t*, const wchar_t*, const wchar_t*, int, int, int);

extern "C" int EnumeratePaired(void* context, Report report) noexcept {
    try {
        Apartment apartment;
        const hstring address = L"System.Devices.Aep.DeviceAddress", major = L"System.Devices.Aep.Bluetooth.Cod.Major";
        const hstring container = L"System.Devices.Aep.ContainerId", connected = L"System.Devices.Aep.IsConnected";
        const hstring manufacturer = L"System.Devices.Aep.Manufacturer", model = L"System.Devices.Aep.ModelName";
        const hstring level = L"System.Devices.BatteryLife";
        auto fields = single_threaded_vector<hstring>({address, major, connected, container, level, manufacturer, model});
        auto paired = DeviceInformation::FindAllAsync(BluetoothDevice::GetDeviceSelectorFromPairingState(true), fields).get();
        std::map<guid, DeviceInformation> containers;
        const hstring makerKey = L"System.Devices.Manufacturer", modelKey = L"System.Devices.ModelName";
        try {
            auto props = single_threaded_vector<hstring>({level, makerKey, modelKey});
            auto devices = DeviceInformation::FindAllAsync(L"", props, DeviceInformationKind::DeviceContainer).get();
            for (auto const& d : devices) {
                try {
                    auto id = guid{d.Id()};
                    if (id != guid{}) containers.emplace(id, d);
                } catch (hresult_error const&) {}
            }
        } catch (hresult_error const&) {}
        for (auto const& d : paired) {
            auto mac = prop<hstring>(d, address);
            if (mac.empty()) continue;
            auto maker = prop<hstring>(d, manufacturer), product = prop<hstring>(d, model);
            int pct = battery(d);
            auto it = containers.find(prop<guid>(d, container));
            if (it != containers.end()) {
                if (pct < 0) pct = battery(it->second);
                if (maker.empty()) maker = prop<hstring>(it->second, makerKey);
                if (product.empty()) product = prop<hstring>(it->second, modelKey);
            }
            report(context, mac.c_str(), d.Name().c_str(), maker.c_str(), product.c_str(),
                   prop<uint16_t>(d, major), prop<bool>(d, connected), pct);
        }
        return 0;
    } catch (...) { return -1; }
}

extern "C" void WatchPaired(HANDLE stop, void* context, void (*changed)(void*)) noexcept {
    try {
        Apartment apartment;
        auto event = std::make_shared<winrt::handle>(CreateEventW(nullptr, FALSE, FALSE, nullptr));
        if (!*event) return;
        auto fields = single_threaded_vector<hstring>({L"System.Devices.Aep.IsConnected", L"System.Devices.BatteryLife"});
        auto watcher = DeviceInformation::CreateWatcher(BluetoothDevice::GetDeviceSelectorFromPairingState(true), fields);
        auto notify = [event](auto const& sender, auto const&) {
            if (sender.Status() == DeviceWatcherStatus::EnumerationCompleted) SetEvent(event->get());
        };
        watcher.Added(notify);
        watcher.Updated(notify);
        watcher.Removed(notify);
        watcher.Start();
        HANDLE handles[] = {stop, event->get()};
        while (WaitForMultipleObjects(2, handles, FALSE, INFINITE) == WAIT_OBJECT_0 + 1) {
            if (WaitForSingleObject(stop, 500) != WAIT_TIMEOUT) break;
            ResetEvent(event->get());
            changed(context);
        }
        watcher.Stop();
    } catch (...) {}
}
