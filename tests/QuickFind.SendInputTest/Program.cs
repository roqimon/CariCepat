using System;
using System.Runtime.InteropServices;

class Program
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct INPUT
    {
        [FieldOffset(0)]
        public uint type;
        [FieldOffset(8)]
        public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    static void Main()
    {
        var inputs = new INPUT[1];
        inputs[0].type = 1; // INPUT_KEYBOARD
        inputs[0].ki.wVk = 0x41; // 'A'
        uint res = SendInput(1, inputs, Marshal.SizeOf(typeof(INPUT)));
        int err = Marshal.GetLastWin32Error();
        Console.WriteLine($"Marshal.SizeOf(INPUT) = {Marshal.SizeOf(typeof(INPUT))}, SendInput res = {res}, err = {err}");
    }
}
