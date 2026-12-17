// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System.Collections.Generic;

namespace Rok.NormalQuestsV378;

public sealed record NormalQuestClaim(bool Applied, bool Replayed, string Reason, long EventId, NormalQuestView Quest, Dictionary<int, long> Resources);
