using System.Text;
using Xunit;

namespace CameoNative;

/// <summary>Exercise caller ownership and status reporting through the unmanaged calling convention.</summary>
public sealed unsafe class BoundaryTests
{
    private static delegate* unmanaged[Cdecl]<byte*, int, double*, byte*, int, int> Eval => &Exports.Evaluate;

    private static delegate* unmanaged[Cdecl]<byte*, int, int, long*, byte*, int, int> Prepare => &Exports.Prepare;
    private static delegate* unmanaged[Cdecl]<long, double*, int, double*, byte*, int, int> Invoke => &Exports.Invoke;
    private static delegate* unmanaged[Cdecl]<long, int> Close => &Exports.Close;

    [Theory]
    [InlineData("return 42", 0)]
    [InlineData("fn scale(n: number) -> number { return n * 2 } return scale", 1)]
    public void HandleIsThreadBoundAndCanBeReleasedOnlyOnce(string text, int function)
    {
        var source = Encoding.UTF8.GetBytes(text);
        byte* error = stackalloc byte[128];
        double output = -1, input = 21;
        long handle = 0;
        fixed (byte* s = source)
            Assert.Equal(0, Prepare(s, source.Length, function, &handle, error, 128));
        long other = handle;
        int foreignStatus = 0;
        var thread = new Thread(() => foreignStatus = Close(other));
        thread.Start();
        thread.Join();
        Assert.Equal(6, foreignStatus);
        Assert.Equal(1, Invoke(handle, &input, 1 - function, &output, error, 128));
        Assert.NotEqual(0, error[0]);
        Assert.Equal(-1, output);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(0, Invoke(handle, function == 0 ? null : &input, function, &output, error, 128));
            Assert.Equal(42, output);
        }
        Assert.Equal(0, Close(handle));
        Assert.Equal(6, Invoke(handle, null, 0, &output, error, 128));
        Assert.Equal(6, Close(handle));
    }

    [Theory]
    [InlineData("return (", 2)]
    [InlineData("error(\"bad\")", 3)]
    [InlineData("return 5", 4)]
    [InlineData("fn f(x: number, y: string) -> number { return x } return f", 4)]
    [InlineData("fn f(x: integer) -> integer { return x } return f", 4)]
    public void FailedPreparationDoesNotPublishAHandle(string text, int status)
    {
        byte* error = stackalloc byte[128];
        var source = Encoding.UTF8.GetBytes(text);
        long handle = -1;
        fixed (byte* s = source)
            Assert.Equal(status, Prepare(s, source.Length, 1, &handle, error, 128));
        Assert.Equal(-1, handle);
        var bytes = new ReadOnlySpan<byte>(error, 128);
        string diagnostic = Encoding.UTF8.GetString(bytes[..bytes.IndexOf((byte)0)]);
        Assert.NotEmpty(diagnostic);
        if (status == 2) Assert.Contains("chunk.cameo", diagnostic);
    }

    [Fact]
    public void InvalidPreparedArgumentsDoNotPublishResults()
    {
        byte b = 255, error = 0;
        double result = -1;
        long handle = -1;
        Assert.Equal(1, Prepare(null, 1, 0, &handle, &error, 1));
        byte* detail = stackalloc byte[64];
        Assert.Equal(1, Prepare(&b, 1, 0, &handle, detail, 64));
        Assert.NotEqual(0, detail[0]);
        Assert.Equal(1, Prepare(&b, 1, 2, &handle, &error, 1));
        Assert.Equal(1, Prepare(&b, -1, 0, &handle, &error, 1));
        Assert.Equal(1, Prepare(&b, 1, 0, null, &error, 1));
        Assert.Equal(1, Prepare(&b, 1, 0, &handle, null, 1));
        Assert.Equal(1, Prepare(&b, 1, 0, &handle, &error, 0));
        Assert.Equal(1, Invoke(0, null, 1, &result, &error, 1));
        Assert.Equal(1, Invoke(0, null, -1, &result, &error, 1));
        Assert.Equal(1, Invoke(0, null, 0, null, &error, 1));
        Assert.Equal(1, Invoke(0, null, 0, &result, null, 1));
        Assert.Equal(1, Invoke(0, null, 0, &result, &error, 0));
        Assert.Equal(-1, result);
        Assert.Equal(-1, handle);
    }

    [Fact]
    public void InvalidArgumentsLeaveOutputAlone()
    {
        byte b = 0, error = 1;
        double output = 42;
        Assert.Equal(1, Eval(null, 1, &output, &error, 1));
        Assert.Equal(0, error);
        Assert.Equal(1, Eval(&b, -1, &output, &error, 1));
        Assert.Equal(1, Eval(&b, 1, null, &error, 1));
        Assert.Equal(1, Eval(&b, 1, &output, null, 0));
        Assert.Equal(1, Eval(&b, 1, &output, &error, 0));
        Assert.Equal(42, output);
    }

    [Theory]
    [InlineData("return (12V * 250mA).in_unit(\"W\").value", 0)]
    [InlineData("return (1V + 1A).value", 2)]
    [InlineData("while true {}", 3)]
    [InlineData("error(\"🌍\")", 3)]
    [InlineData("return 1V", 4)]
    [InlineData("return 1, 2", 4)]
    [InlineData("record R { v: number }\nreturn json.decodeAs<R>('{\"v\":3}').value().v", 0)]
    [InlineData("""
        enum Role { "admin", "user" }
        enum Flag : integer { Enabled = 1, Ready = 2 }
        record Config { role: Role, flag: Flag, volts: number }
        let cfg = json.decodeAs<Config>('{"role":"admin","flag":1,"volts":3}').value()
        return cfg.volts
        """, 0)]
    public void EvaluationPreservesStatusAndOutput(string source, int status)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var buffer = new byte[512];
        double output = -1;
        delegate* unmanaged[Cdecl]<long> allocated = &Exports.Allocated;
        long before = allocated();
        fixed (byte* input = bytes, error = buffer)
        {
            Assert.Equal(status, Eval(input, bytes.Length, &output, error, 256));
        }
        Assert.True(allocated() > before);
        Assert.Equal(status == 0 ? 3 : -1, output);
        Assert.Equal(status == 0, buffer[0] == 0);
    }

    [Fact]
    public void EmptySourceIsValidAndDiagnosticsAreTerminated()
    {
        // Keep extra sentinel space so a misplaced terminator is observable.
        byte input = 0;
        var bytes = Enumerable.Repeat((byte)0x55, 128).ToArray();
        double output = -1;
        fixed (byte* error = bytes)
        {
            Assert.Equal(4, Eval(&input, 0, &output, error, 64));
            Array.Fill(bytes, (byte)0x55);
            input = 255;
            Assert.Equal(1, Eval(&input, 1, &output, error, 64));
        }
        var expected = Encoding.UTF8.GetBytes("Invalid UTF-8 source\0");
        Assert.Equal(expected, bytes[..expected.Length]);
        Assert.All(bytes[expected.Length..], b => Assert.Equal(0x55, b));
        Assert.Equal(-1, output);
    }

    [Fact]
    public void TruncationStopsAtFirstScalarThatDoesNotFit()
    {
        // Only one byte is left for text. Skipping the globe to emit "x" would corrupt the prefix.
        byte[] source = Encoding.UTF8.GetBytes("error(\"🌍x\")");
        byte[] prefix = Encoding.UTF8.GetBytes("chunk.cameo:1: ");
        var bytes = new byte[64];
        double output = -1;
        fixed (byte* input = source, error = bytes)
        {
            Assert.Equal(3, Eval(input, source.Length, &output, error, prefix.Length + 2));
        }
        Assert.Equal(prefix, bytes[..prefix.Length]);
        Assert.Equal(0, bytes[prefix.Length]);
    }

    [Fact]
    public void MalformedSourceRespectsBufferBounds()
    {
        byte invalid = 255;
        double output = 7;
        byte* error = stackalloc byte[8];
        error[2] = 42;
        Assert.Equal(1, Eval(&invalid, 1, &output, error, 2));
        Assert.Equal(7, output);
        Assert.Equal(0, error[1]);
        Assert.Equal(42, error[2]);
    }
}
