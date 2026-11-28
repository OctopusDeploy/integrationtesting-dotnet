using System.Diagnostics;

namespace Octopus.IntegrationTesting;

[DebuggerDisplay("[{Name}] {Type}")]
public record struct Column(string Name, string Type, bool IsIdentity);
