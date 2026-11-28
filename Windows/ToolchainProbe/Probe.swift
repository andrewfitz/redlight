import Foundation
import WinSDK

typealias Query = @convention(c) (
    UInt32, UnsafeMutablePointer<UInt16>, UnsafeMutablePointer<UInt16>,
    UnsafeMutablePointer<UInt32>
) -> UInt32

#if arch(arm64)
let compiledMachine: UInt16 = 0xAA64 // IMAGE_FILE_MACHINE_ARM64
#elseif arch(x86_64)
let compiledMachine: UInt16 = 0x8664 // IMAGE_FILE_MACHINE_AMD64
#else
#error("The toolchain probe supports ARM64 and x64.")
#endif

struct ProbeStatus: Encodable {
    let ok: Bool
    let stage: String
    let abiVersion: UInt32?
    let abiStatus: UInt32?
    let win32Error: UInt32?
    let processMachine: UInt16?
    let nativeMachine: UInt16?
    let effectiveProcessMachine: UInt16?
    let localizedMonth: String?
}

func emit(
    _ stage: String, exitCode: UInt32, abiVersion: UInt32? = nil,
    abiStatus: UInt32? = nil, win32Error: UInt32? = nil,
    processMachine: UInt16? = nil, nativeMachine: UInt16? = nil, localizedMonth: String? = nil
) -> UInt32 {
    let result = ProbeStatus(
        ok: exitCode == 0, stage: stage, abiVersion: abiVersion, abiStatus: abiStatus,
        win32Error: win32Error, processMachine: processMachine, nativeMachine: nativeMachine,
        effectiveProcessMachine: abiStatus == 0 ? compiledMachine : processMachine,
        localizedMonth: localizedMonth
    )
    let encoder = JSONEncoder()
    encoder.outputFormatting = .sortedKeys
    let payload: Data
    do {
        payload = try encoder.encode(result)
    } catch {
        let message = #"{"ok":false,"stage":"encoding"}"# + "\n"
        FileHandle.standardOutput.write(Data(message.utf8))
        return 5
    }
    FileHandle.standardOutput.write(payload + Data([0x0A]))
    return exitCode
}

func defaultDLLPath() -> String? {
    var executablePath = [WCHAR](repeating: 0, count: 32768)
    let capacity = DWORD(executablePath.count)
    let length = Int(GetModuleFileNameW(nil, &executablePath, capacity))
    guard length > 0, length < Int(capacity) else { return nil }
    let path = String(decoding: executablePath.prefix(length), as: UTF16.self)
    guard let separator = path.lastIndex(of: "\\") else { return nil }
    return String(path[...separator]) + "RedlightProbe.dll"
}

func run() -> UInt32 {
    var arguments = CommandLine.arguments.dropFirst()
    var dllOverride: String?
    var abiVersion: UInt32 = 1
    var auditRuntime = false

    while let option = arguments.popFirst() {
        if option == "--audit-runtime" {
            auditRuntime = true
            continue
        }
        guard let value = arguments.popFirst() else {
            return emit("arguments", exitCode: 1)
        }
        switch option {
        case "--dll":
            dllOverride = value
        case "--abi-version":
            guard let requestedVersion = UInt32(value) else {
                return emit("arguments", exitCode: 1)
            }
            abiVersion = requestedVersion
        default:
            return emit("arguments", exitCode: 1)
        }
    }

    guard let path = dllOverride ?? defaultDLLPath() else {
        return emit("executablePath", exitCode: 2, win32Error: GetLastError())
    }

    // GetFullPathNameW preserves Windows drive and UNC path semantics.
    let pathUTF16 = Array(path.utf16) + [0]
    var absolutePath = [WCHAR](repeating: 0, count: 32768)
    let capacity = DWORD(absolutePath.count)
    let length = GetFullPathNameW(pathUTF16, capacity, &absolutePath, nil)
    guard length > 0, length < capacity else {
        return emit("dllPath", exitCode: 2, win32Error: length == 0 ? GetLastError() : DWORD(ERROR_INSUFFICIENT_BUFFER))
    }

    guard let library = LoadLibraryExW(
        absolutePath, nil, DWORD(LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32)
    ) else {
        return emit("load", exitCode: 2, win32Error: GetLastError())
    }
    defer { _ = FreeLibrary(library) }

    let (export, symbolError) = "redlight_probe_query_v1".withCString { name in
        let symbol = GetProcAddress(library, name)
        return (symbol, symbol == nil ? GetLastError() : 0)
    }
    guard let export else {
        return emit("symbol", exitCode: 3, win32Error: symbolError)
    }

    let query = unsafeBitCast(export, to: Query.self)
    var processMachine = UInt16.max
    var nativeMachine = UInt16.max
    var win32Error = UInt32.max
    let status = query(abiVersion, &processMachine, &nativeMachine, &win32Error)
    var localizedMonth: String?
    if auditRuntime, status == 0 {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "fr_FR")
        formatter.timeZone = TimeZone(secondsFromGMT: 0)
        formatter.dateFormat = "MMMM"
        localizedMonth = formatter.string(from: Date(timeIntervalSince1970: 0))
    }
    let exitCode = emit(
        "query", exitCode: status == 0 ? 0 : 4, abiVersion: abiVersion, abiStatus: status,
        win32Error: win32Error, processMachine: processMachine, nativeMachine: nativeMachine,
        localizedMonth: localizedMonth
    )
    if auditRuntime, exitCode == 0 {
        // Keep the DLL and runtime loaded until the caller finishes inspecting the process.
        _ = readLine()
    }
    return exitCode
}

ExitProcess(run())
