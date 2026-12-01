using System.ComponentModel;

namespace AgentMemoryService.Models;

public record class MemoryUpdate(
    [property: Description("One change for each user attribute that the latest user message adds, updates, corrects, or negates. Empty when the message contains no new stable fact and negates nothing.")] IEnumerable<MemoryChange> Changes);

/// <summary>
/// The new state of a single user attribute, together with the known facts it supersedes.
/// </summary>
/// <remarks>
/// The properties are declared in reasoning order (attribute, replaced facts, current values, and finally the statement) because
/// the model generates structured output sequentially. Identifying the matching known facts and enumerating the values that are
/// still true before writing the statement makes the model consolidate values into a single memory, and rewrite it when only some
/// values are negated, instead of creating duplicates or deleting the whole memory.
/// </remarks>
public record class MemoryChange(
    [property: Description("The single attribute being changed, for example 'food allergies', 'current residence', 'origin', 'pets', 'spoken languages', or 'job role'.")] string Attribute,
    [property: Description("Exact texts of all the known facts about exactly the same attribute. They are deleted and replaced by Fact. Empty when no known fact describes the same attribute.")] IEnumerable<string> ReplacedFacts,
    [property: Description("All the values of the attribute that are true after the latest user message: the values of the replaced facts that are not negated, plus the new values. Empty only when every value has been negated.")] IEnumerable<string> CurrentValues,
    [property: Description("A self-contained statement containing exactly the CurrentValues, stored in place of the replaced facts. Null when CurrentValues is empty.")] string? Fact);
