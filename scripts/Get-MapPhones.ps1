$devices = Get-PnpDevice -PresentOnly -InstanceId 'BTHENUM\*' -ErrorAction Stop
$phones = @{}
foreach ($device in $devices) {
    if ($device.InstanceId -match '^BTHENUM\\DEV_([0-9A-F]{12})\\') {
        $phones[$Matches[1]] = $device.FriendlyName
    }
}
foreach ($device in $devices) {
    if ($device.InstanceId -match '^BTHENUM\\\{00001132-0000-1000-8000-00805F9B34FB\}.*&([0-9A-F]{12})_' -and
        $phones.ContainsKey($Matches[1])) {
        $address = $Matches[1]
        [PSCustomObject]@{
            Phone = $phones[$address]
            BluetoothAddress = $address -replace '(..)(?!$)', '$1:'
        }
    }
}
