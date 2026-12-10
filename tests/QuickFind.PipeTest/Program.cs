using System;
using System.IO.Pipes;

class PipeTest
{
    static void Main()
    {
        Console.WriteLine("Testing connection to pipe: Everything Service");
        try
        {
            using var client = new NamedPipeClientStream(".", "Everything Service", PipeDirection.InOut);
            client.Connect(1000);
            Console.WriteLine("Connected successfully to pipe!");
        }
        catch (Exception ex)
        {
            Console.WriteLine("Failed to connect: " + ex.Message);
        }
    }
}
