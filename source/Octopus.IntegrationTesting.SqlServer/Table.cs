using System.Diagnostics;

namespace Octopus.IntegrationTesting;

[DebuggerDisplay("[{Schema}].[{Name}]")]
public record struct Table(string Schema, string Name);
