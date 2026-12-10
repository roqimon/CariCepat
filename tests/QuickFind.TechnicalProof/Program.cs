using System;
using System.Runtime.InteropServices;
using System.Threading;

public class TestPhysicalKey
{
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    public static void Main()
    {
        Console.WriteLine("Testing physical key polling for 4 seconds. Please press Alt or Space!");
        for (int i = 0; i < 40; i++)
        {
            Thread.Sleep(100);
            short alt = GetAsyncKeyState(0x12);
            short sp = GetAsyncKeyState(0x20);
            if ((alt & 0x8000) != 0 || (sp & 0x8000) != 0)
            {
                Console.WriteLine("DETECTED KEY! Alt=" + ((alt & 0x8000) != 0) + ", Space=" + ((sp & 0x8000) != 0));
            }
        }
    }
}
