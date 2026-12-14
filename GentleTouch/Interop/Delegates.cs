using FFXIVClientStructs.FFXIV.Client.System.Input;
using GentleTouch.Interop.DualSense;

namespace GentleTouch.Interop;

public static class Delegates
{
    // The native PadDevice update slot reads the frame delta from XMM1 in the 7.58 client.
    internal unsafe delegate void UpdatePadDevice(PadDevice* padDevice, float deltaTime);

    internal unsafe delegate int WriteFileHidDOutputReport(int hidDevice, OutputReportUSB* outputReport, ushort reportLength);

    internal unsafe delegate void ParseRawInputReport(byte* device, byte* rawReport, int reportLength, byte reportOffset, nint parsedReport);
}
