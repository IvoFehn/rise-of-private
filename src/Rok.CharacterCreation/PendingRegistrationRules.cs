using System.Text.Json;

namespace Rok.CharacterCreation;

// The client currently displays two normal characters per kingdom. Larger
// limits need a proven native display update. This does not prove the original
// server's admission or naming policy.
public sealed record PendingRegistrationRules(string Revision,int MaxPerKingdom)
{
 public static PendingRegistrationRules Load(string path)
 {
  using var json=JsonDocument.Parse(File.ReadAllText(path));
  var node=json.RootElement.GetProperty("registration");
  var revision=node.GetProperty("revision").GetString();var maximum=node.GetProperty("maxPerKingdom").GetInt32();
  if(string.IsNullOrWhiteSpace(revision) || revision.Length>100 || maximum!=2)
   throw new InvalidOperationException("Registration rules differ from the inspected client display; native compatibility proof required");
  return new(revision,maximum);
 }
 public void Validate()
 {
  if(string.IsNullOrWhiteSpace(Revision) || Revision.Length>100 || MaxPerKingdom!=2)
   throw new InvalidOperationException("Invalid or unproven pending registration policy");
 }
}
