using System;
using System.Threading;
using System.Windows;
using QuickFind.Presentation;

class Program
{
    [STAThread]
    static void Main()
    {
        try
        {
            var app = new App();
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            timer.Tick += (s, e) =>
            {
                Console.WriteLine("App survived 3 seconds!");
                app.Shutdown();
            };
            timer.Start();
            app.Run();
            Console.WriteLine("App exited normally.");
        }
        catch (Exception ex)
        {
            Console.WriteLine("Crash: " + ex.ToString());
        }
    }
}
