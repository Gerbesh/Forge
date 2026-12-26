#if PLAYER
using System.Text.Json;

namespace Forge;

// Keep the proof shape stable. Different releases independently run their own
// trusted game module and compare every branch, not just the visible world.
internal static class ReplayProof
{
    internal static object Create(Session session, bool verifyPoints = false)
    {
        var branches = new List<object>();
        foreach (var branch in session.List().EnumerateArray())
        {
            string key = branch.GetProperty("branch").GetString()!;
            var head = session.Read(key);
            if (session.Read(key, cold: true).Hash() != head.Hash()) throw new InvalidDataException("Cold replay diverged");
            var points = branch.GetProperty("points").EnumerateArray().Select(p =>
            {
                string name = p.GetProperty("name").GetString()!;
                string hash = session.Read(key, point: name).Hash();
                if (verifyPoints && session.Read(key, point: name, cold: true).Hash() != hash)
                    throw new InvalidDataException($"Cold replay diverged at {key}/{name}");
                return new { name, hash };
            }).ToArray();
            branches.Add(new { key, head.Tick, hash = head.Hash(), points });
        }
        return new { session.Branch, session.Rejection, branches,
                     log = Wire.Digest(JsonSerializer.SerializeToUtf8Bytes(session.Dump(), Wire.Json)) };
    }
}
#endif
