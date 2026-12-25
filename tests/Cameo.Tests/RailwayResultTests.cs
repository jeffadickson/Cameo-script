using Cameo;
using Cameo.Runtime.Interop;
using Xunit;

namespace RailwayForge
{
    /// <summary>The public shape of RailwayForge's result, so that these tests need no reference to that library.</summary>
    public readonly struct Result<T, TError>
    {
        private readonly byte _state;
        private readonly object? _payload;
        public Result(T value) { _state = 1; _payload = value; }
        public Result(TError error) { _state = 2; _payload = error; }
        public bool HasValue => _state != 0;
        public bool IsOk => _state == 1;
        public object? Value => _payload;
    }
}

namespace Cameo.Tests
{
    using RailwayForge;

    /// <summary>C# hosts that keep errors as values pass them to scripts as they are.</summary>
    public sealed class RailwayResultTests
    {
        public sealed class Host
        {
            [Expose] public Result<long, string> Half(long n) => n % 2 == 0 ? new(n / 2) : new($"{n} is odd");
            // The value and the error have the same type: only the constructor's place tells them apart.
            [Expose] public Result<string, string> Twin(bool good) => good ? Make(0, "fine") : Make(1, "broken");
            [Expose] public string Tell(Result<string, string> r) => (r.IsOk ? "ok " : "err ") + r.Value;
            [Expose] public Result<long, string> Unset() => default;

            private static Result<string, string> Make(int which, string text) =>
                (Result<string, string>)typeof(Result<string, string>).GetConstructors()[which].Invoke([text]);
        }

        [Fact]
        public void Scripts_match_on_them_and_pass_them_back()
        {
            using var engine = new CameoEngine();
            engine.Expose("host", new Host());
            var r = engine.RunString("""
                let show = (n: integer) => match host.half(n) { Ok(v) => $"half is {v}", Err(e) => $"no: {e}" }
                return $"{show(8)}, {show(7)}, {host.tell(host.twin(true))}, {host.tell(host.twin(false))}"
                """);
            Assert.Equal("half is 4, no: 7 is odd, ok fine, err broken", r[0].AsString);
        }

        [Fact]
        public void One_that_was_never_set_is_reported()
        {
            using var engine = new CameoEngine();
            engine.Expose("host", new Host());
            var error = Assert.ThrowsAny<Exception>(() => engine.RunString("return host.unset()"));
            Assert.Contains("never set", error.Message);
        }
    }
}
