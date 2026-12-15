namespace NanoHello;

using System;

public static class Program
{        
    public static void Main() => 
        Console.WriteLine($"hello from nanoCLR {System.Reflection.Assembly.GetAssembly(typeof(System.Object))?.GetName().Version.ToString()} on QNX.");
}

