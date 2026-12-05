function Get-RedlightPhysicalArchitecture([string]$Name) {
    switch ($Name) {
        'arm64' { @{ name = 'ARM64'; processor = 12; machine = 0xaa64 } }
        'x64' { @{ name = 'x64'; processor = 9; machine = 0x8664 } }
        default { throw 'Expected an ARM64 or x64 Redlight package.' }
    }
}

function Assert-RedlightNativePowerShell($Platform, [string]$NativeSource) {
    if (-not ('RedlightAcceptance.Native' -as [type])) { Add-Type -Path $NativeSource }
    $process = [Diagnostics.Process]::GetCurrentProcess()
    try {
        $emulated, $native, $effective, $queryError = [RedlightAcceptance.Native]::ProcessMachines($process.Handle)
        if ($native -ne $Platform.machine -or $emulated -ne 0 -or (!$queryError -and $effective -ne $Platform.machine)) {
            throw "Use native $($Platform.name) Windows PowerShell to match the product ZIP."
        }
    }
    finally { $process.Dispose() }
}

function Get-RedlightPeMachine([IO.Stream]$Stream, [long]$Length) {
    $reader = [IO.BinaryReader]::new($Stream, [Text.Encoding]::UTF8, $true)
    try {
        if ($Length -lt 64 -or $reader.ReadUInt16() -ne 0x5a4d) { return }
        if ($reader.ReadBytes(58).Length -ne 58) { return }
        $offset = $reader.ReadInt32()
        if ($offset -lt 64 -or $offset -gt $Length - 6) { return }
        if ($Stream.CanSeek) { $Stream.Position = $offset }
        else {
            $remaining = $offset - 64
            while ($remaining -gt 0) {
                $count = [Math]::Min($remaining, 4096)
                if ($reader.ReadBytes($count).Length -ne $count) { return }
                $remaining -= $count
            }
        }
        if ($reader.ReadUInt32() -eq 0x4550) { $reader.ReadUInt16() }
    }
    finally { $reader.Dispose() }
}

function Assert-RedlightNativePayload([string]$ArchivePath, [string]$PackageName, [int]$Machine) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        foreach ($name in 'Redlight.Host.exe', 'RedlightShell.exe', 'redlight.exe') {
            $entries = @($archive.Entries | Where-Object FullName -ieq "$PackageName/$name")
            if ($entries.Count -ne 1 -or $entries[0].FullName -cne "$PackageName/$name") {
                throw "The product ZIP must contain exactly one $name in its package directory."
            }
            $entry = $entries[0]
            $stream = $entry.Open()
            try {
                $actual = Get-RedlightPeMachine $stream $entry.Length
                if ($actual -ne $Machine) { throw ('{0} in the product ZIP must have PE machine 0x{1:x4}.' -f $name, $Machine) }
            }
            finally { $stream.Dispose() }
        }
    }
    finally { $archive.Dispose() }
}

function Get-RedlightSetupRegistration {
    $path = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Redlight'
    try { Get-ItemProperty -LiteralPath $path -ErrorAction Stop }
    catch [System.Management.Automation.ItemNotFoundException] { $null }
}

function Get-RedlightPathItem([string]$Path) {
    try { Get-Item -LiteralPath $Path -Force -ErrorAction Stop }
    catch [System.Management.Automation.ItemNotFoundException] { $null }
}

function Get-RedlightFileFacts([string]$Path, [bool]$ReadMachine) {
    $item = Get-RedlightPathItem $Path
    if (!$item) { return @{ status = 'missing' } }
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        return @{ status = 'mismatch' }
    }

    $stream = [IO.File]::Open($item.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $facts = @{ status = 'read' }
        if ($ReadMachine) {
            $machine = Get-RedlightPeMachine $stream $stream.Length
            if (!$machine) { return @{ status = 'mismatch' } }
            $facts.machine = '0x{0:x4}' -f $machine
            $stream.Position = 0
        }
        $facts.sha256 = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash
        return $facts
    }
    finally { $stream.Dispose() }
}

function Get-RedlightInstalledObservation([string]$LocalAppData, [string]$PayloadDirectory, [string]$PayloadVersion,
    [string]$Architecture) {
    $platform = Get-RedlightPhysicalArchitecture $Architecture
    $machine = '0x{0:x4}' -f $platform.machine
    $result = [ordered]@{
        status = 'inaccessible'
        reason = 'Could not read the per-user setup registration.'
        packageVersion = $PayloadVersion
        architecture = $platform.name
    }
    try {
        $registration = Get-RedlightSetupRegistration
        if (!$registration) {
            $result.status = 'missing'
            $result.reason = 'No per-user setup registration was found.'
            return $result
        }

        $programs = Join-Path $LocalAppData 'Programs'
        $install = Join-Path $programs 'Redlight'
        $result.registration = [ordered]@{
            productIdMatches = $registration.ProductId -is [string] -and
                $registration.ProductId -ceq 'Redlight.Windows.PerUser.37f92d88-6913-4915-b902-9dcc504215fa'
            canonicalLocationMatches = $registration.InstallLocation -is [string] -and
                [string]::Equals($registration.InstallLocation, $install, [StringComparison]::OrdinalIgnoreCase)
            versionMatches = $registration.DisplayVersion -is [string] -and $registration.DisplayVersion -ceq $PayloadVersion
        }
        if ($registration.DisplayVersion -is [string] -and $registration.DisplayVersion -match '^\d+\.\d+\.\d+$') {
            $result.registration.version = $registration.DisplayVersion
        }
        if (!$result.registration.productIdMatches -or !$result.registration.canonicalLocationMatches) {
            $result.status = 'mismatch'
            $result.reason = 'Registration does not identify the canonical per-user Redlight installation.'
            return $result
        }

        $result.reason = 'Could not access the canonical per-user installation.'
        foreach ($directory in $LocalAppData, $programs, $install) {
            $item = Get-RedlightPathItem $directory
            if (!$item) {
                $result.status = 'missing'
                $result.reason = 'The registered installation directory is missing.'
                return $result
            }
            if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                $result.status = 'mismatch'
                $result.reason = 'The canonical installation path is redirected or is not a directory.'
                return $result
            }
        }

        $result.files = [ordered]@{}
        $names = 'Redlight.Host.exe', 'RedlightShell.exe', 'redlight.exe', 'Redlight.Host.dll',
            'RedlightShell.dll', 'Redlight.Engine.dll', 'Redlight.Output.dll', 'Redlight.Updates.dll', 'SHA256SUMS.txt'
        foreach ($name in $names) {
            $entry = [ordered]@{ status = 'inaccessible' }
            $result.files[$name] = $entry
            $native = $name.EndsWith('.exe')
            try {
                $expected = Get-RedlightFileFacts (Join-Path $PayloadDirectory $name) $native
                if ($expected.status -ne 'read' -or ($native -and $expected.machine -ne $machine)) { continue }
                $entry.packageSha256 = $expected.sha256
                $actual = Get-RedlightFileFacts (Join-Path $install $name) $native
                $entry.status = $actual.status
                if ($actual.status -eq 'read') {
                    $entry.installedSha256 = $actual.sha256
                    if ($native) { $entry.machine = $actual.machine }
                    $entry.status = if ($actual.sha256 -eq $expected.sha256 -and (!$native -or $actual.machine -eq $machine)) {
                        'match'
                    } else { 'mismatch' }
                }
            }
            catch { $entry.status = 'inaccessible' }
        }

        $statuses = @($result.files.Values | ForEach-Object { $_.status })
        if (!$result.registration.versionMatches -or 'mismatch' -in $statuses) {
            $result.status = 'mismatch'
            $result.reason = 'The registered version or a sampled file differs from the kit payload.'
        } elseif ('missing' -in $statuses) {
            $result.status = 'missing'
            $result.reason = 'A sampled Redlight file is missing from the installation.'
        } elseif ('inaccessible' -in $statuses) {
            $result.reason = 'Could not read a sampled file or verify its kit counterpart.'
        } else {
            $result.status = 'match'
            $result.reason = "Registration and the sampled $($platform.name) executables, managed libraries, and manifest match the kit."
        }
    }
    catch { }
    return $result
}
