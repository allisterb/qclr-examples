using System;
using System.Runtime.InteropServices;

Console.WriteLine($"hello from {RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture} on QNX.");

Console.WriteLine(string.Join(",", System.Linq.Enumerable.Range(1, 5)));
