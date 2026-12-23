using System.Runtime.CompilerServices;

// Lets the tests check the heap walker against ClrMD directly.
[assembly: InternalsVisibleTo("DotNetDump.Tests")]