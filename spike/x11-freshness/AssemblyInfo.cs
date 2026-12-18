using System.Runtime.Versioning;

// This spike drives X11SelectionSource, so it is Linux-only by construction.
// Saying so at assembly level keeps CA1416 silent on every call site.
[assembly: SupportedOSPlatform("linux")]
