using System.Security.Cryptography;
using System.Text.Json;
using Pegasus.Core.Identity;

namespace Pegasus.Web.Mcp;

internal static class AutomationReplayHash
{
    public static string For(string tool, ActionActor actor, object request) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Tool = tool,
            actor.Kind,
            actor.SubjectId,
            Roles = actor.Roles.OrderBy(role => role).ToArray(),
            Request = request
        })));
}
