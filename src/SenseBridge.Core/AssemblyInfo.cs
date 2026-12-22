using System.Runtime.InteropServices;

// Native libraries by name come from System32 only, never from the app folder, PATH or the current folder;
// hidapi.dll is loaded by its full path (HidApiNative).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
