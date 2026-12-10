using System;
using System.Runtime.InteropServices;

class Program
{
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    static void Main()
    {
        Console.WriteLine("VK_MENU: " + GetAsyncKeyState(0x12));
        Console.WriteLine("VK_SPACE: " + GetAsyncKeyState(0x20));
    }
}
