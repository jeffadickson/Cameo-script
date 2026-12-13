using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cameo.Templates;

public sealed partial class TemplateProgram
{
    // A closed subset of already type-checked bytecode. No expression evaluator,
    // string substitution or executable model data is involved in this path.
    private sealed class TextProjection(string[] fields, Instruction[] instructions)
    {
        internal sealed class Input(string[][] values, long stepBound)
        {
            internal readonly string[][] Values = values;
            internal readonly long StepBound = stepBound;

            // A successful ordinary render establishes the exact invariant UTF-16
            // length under the default limits. Concurrent first calls agree.
            internal int PlainLength = -1;
        }

        internal static TextProjection? TryCompile(JsonObject schema, IEnumerable<TemplateNode> tree)
        {
            var properties = schema["properties"]!.AsObject();
            var slots = new Dictionary<string, int>(StringComparer.Ordinal);
            var lists = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, field) in properties)
            {
                if ((string?)field!["type"] == "array" && (string?)field["items"]!["type"] == "string")
                    lists.Add(key);
                else if ((string?)field["type"] != "string") return null;
                slots.Add(key, slots.Count);
            }

            Instruction[]? Plan(IEnumerable<TemplateNode> nodes, string? item, bool allowLoop)
            {
                var steps = new List<Instruction>();
                foreach (var node in nodes)
                {
                    var tag = node.Token;
                    switch (tag.Kind)
                    {
                        case "text":
                            steps.Add(new(tag));
                            break;
                        case "print":
                            if (tag.Text == item) steps.Add(new(tag, CurrentItem));
                            else if (!lists.Contains(tag.Text) && slots.TryGetValue(tag.Text, out int slot))
                                steps.Add(new(tag, slot));
                            else return null;
                            break;
                        case "for" when allowLoop:
                            var (index, name, path) = Loop(tag);
                            if (index != null || !lists.Contains(path) || slots.ContainsKey(name)) return null;
                            var body = Plan(node.Body, name, false);
                            var between = Plan(node.Alternatives.Where(a => a.Token.Kind == "between")
                                .SelectMany(a => a.Body), name, false);
                            var empty = Plan(node.Alternatives.Where(a => a.Token.Kind == "else")
                                .SelectMany(a => a.Body), null, false);
                            if (body == null || between == null || empty == null) return null;
                            steps.Add(new(tag, slots[path], new(body, between, empty)));
                            break;
                        default: return null;
                    }
                }
                return steps.ToArray();
            }

            var plan = Plan(tree, null, true);
            return plan == null ? null : new(slots.Keys.ToArray(), plan);
        }

        // Bind the original snapshot, never an object augmented by schema defaults.
        // Missing fields require the VM's normal typed decode diagnostics.
        internal Input? Bind(string json)
        {
            // Bound the additional decoded data held per live snapshot and program.
            if (json.Length > 262_144) return null;
            using var document = JsonDocument.Parse(json);
            var values = new string[fields.Length][];
            long bound = 64 + 4L * fields.Length;
            for (int i = 0; i < fields.Length; i++)
            {
                if (!document.RootElement.TryGetProperty(fields[i], out var field)) return null;
                if (field.ValueKind == JsonValueKind.String) values[i] = [field.GetString()!];
                else
                {
                    // Each array element costs a decode poll before any output.
                    int length = field.GetArrayLength();
                    bound += length;
                    var rows = new string[length];
                    int at = 0;
                    foreach (var row in field.EnumerateArray()) rows[at++] = row.GetString()!;
                    values[i] = rows;
                }
            }
            // Overcount calls (tostring + output), iterator calls and back edges.
            // With no nested loops, the worst case is linear in visited fragments.
            foreach (var op in instructions)
            {
                bound += 8;
                if (op.Repeat is { } loop)
                    bound += 4L * loop.Empty.Length + values[op.Slot].Length *
                        (8L + 4L * (loop.Body.Length + loop.Between.Length));
            }
            return new(values, bound);
        }

        internal string Render(Input input, int length) =>
            string.Create(length, (Plan: this, Input: input), static (buffer, state) =>
                state.Plan.Write(state.Input, null, default, buffer));

        // Only the fixed-size plain string path writes directly into the destination.
        // All caller-owned writers, escaping and custom limits use the shared emitter.
        internal void Write(Input input, Action<TemplateToken, string>? emit, CancellationToken cancellation,
            Span<char> buffer = default)
        {
            int position = 0;
            void Fragment(Instruction op, string current, Span<char> destination)
            {
                var text = op.Slot switch
                {
                    Literal => op.Tag.Text,
                    CurrentItem => current,
                    _ => input.Values[op.Slot][0]
                };
                if (emit != null) emit(op.Tag, text);
                else
                {
                    text.AsSpan().CopyTo(destination[position..]);
                    position += text.Length;
                }
            }

            foreach (var op in instructions)
            {
                if (op.Repeat is not { } loop) { Fragment(op, "", buffer); continue; }
                var rows = input.Values[op.Slot];
                if (rows.Length == 0)
                    foreach (var part in loop.Empty) Fragment(part, "", buffer);
                for (int i = 0; i < rows.Length; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (i != 0)
                        foreach (var part in loop.Between) Fragment(part, rows[i], buffer);
                    foreach (var part in loop.Body) Fragment(part, rows[i], buffer);
                }
            }
            if (emit == null && position != buffer.Length)
                throw new InvalidOperationException("Projection length changed");
        }
    }

    private const int Literal = -2, CurrentItem = -1;
    private sealed record Instruction(TemplateToken Tag, int Slot = Literal, Repetition? Repeat = null);
    private sealed record Repetition(Instruction[] Body, Instruction[] Between, Instruction[] Empty);
}
