using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>What a value can be. SQL columns are only as strict as their declaration, so this is a set.</summary>
[Flags]
internal enum SqlKinds { None = 0, Null = 1, Int = 2, Real = 4, Text = 8, Blob = 16, Bool = 32, Number = Int | Real, Any = Null | Number | Text | Blob }

/// <summary>How a column converts what it is compared with.</summary>
internal enum SqlAffinity { None, Text, Numeric, Real, Unknown }

/// <summary>A column of a table or statement and what its declaration guarantees.</summary>
internal sealed class SqlColumn(string name)
{
    internal string Name => name;
    internal SqlKinds Kinds = SqlKinds.Any;
    internal SqlAffinity Affinity = SqlAffinity.Unknown;
    /// <summary>Text is compared byte by byte unless told otherwise.</summary>
    internal bool Binary;
    /// <summary>First column of an index, so that a range of it can be tested without reading the table.</summary>
    internal bool Indexed;
}

/// <summary>A table, or a statement given as text.</summary>
internal sealed class SqlTable
{
    internal string Name = "";
    internal List<SqlColumn> Columns = [];
    /// <summary>Expressions that number the rows without ties, in the order in which the table is read. Empty: the rows have no order of their own.</summary>
    internal List<string> Key = [];
    /// <summary>The statement and the values of its <c>?</c>, when this is not a table.</summary>
    internal string? Text;
    internal Value[] Values = [];
    /// <summary>Why steps on it cannot become SQL, or null.</summary>
    internal string? Closed;
}

/// <summary>What the rows of a column really hold, read in the same snapshot as the query.</summary>
internal readonly record struct SqlFacts(SqlKinds Kinds, double Low = double.NegativeInfinity, double High = double.PositiveInfinity);

/// <summary>
/// The spelling of one SQL engine. Everything else in <see cref="SqlTranslator"/> is common SQL:92 with
/// window functions. SQLite is the only engine included; a SQL Server, PostgreSQL or MySQL
/// dialect needs this and an <see cref="ISqlSession"/> over its driver.
/// </summary>
internal interface ISqlDialect
{
    string Name { get; }
    /// <summary>A quoted identifier. It must never be read as a string.</summary>
    string Quote(string identifier);
    /// <summary>The placeholder of the n-th bound value, from 1.</summary>
    string Parameter(int n);
    /// <summary>Equality that is true for two NULLs and never NULL (<c>IS</c>, <c>IS NOT DISTINCT FROM</c>, <c>&lt;=&gt;</c>).</summary>
    string Same(string a, string b);
    /// <summary>The expression without the conversions its column would apply to the other operand.</summary>
    string Plain(string expression);
    /// <summary>Makes text compare byte by byte, as the VM does.</summary>
    string Bytewise(string expression);
    string ToReal(string expression);
    /// <summary>The clause that skips rows and limits their number; either can be null.</summary>
    string Limit(string? count, string? offset);
    /// <summary>A named result that is computed once, exactly as it would be on its own.</summary>
    string Materialized(string name, string statement);
}

/// <summary>One database while a query is planned and read: a read-only snapshot.</summary>
internal interface ISqlSession : IDisposable
{
    ISqlDialect Dialect { get; }
    /// <summary>True if text is stored as the bytes the VM sees, so that equality and order agree.</summary>
    bool BytewiseText { get; }
    /// <summary>Facts about columns of a table. <paramref name="exact"/> asks for int and real apart and for the range.</summary>
    SqlFacts Facts(SqlTable table, SqlColumn column, bool exact, IReadOnlySet<string> alsoUsed);
    /// <summary>The checks made for facts since the session began, for <c>explain()</c>.</summary>
    IReadOnlyList<string> Checks { get; }
    /// <summary>Runs one statement. Every value is bound, never written into the text.</summary>
    ISqlRows Open(string sql, IReadOnlyList<Value> values);
}

/// <summary>The rows of a running statement.</summary>
internal interface ISqlRows : IDisposable
{
    bool Next();
    /// <summary>A column of the current row. <paramref name="truth"/>: a comparison, 0 or 1.</summary>
    Value Get(int column, bool truth);
}

/// <summary>A table or statement of a database as the source of a query.</summary>
internal interface ISqlSource
{
    object Database { get; }
    ISqlSession Begin(LuaState L);
    SqlTable Describe(ISqlSession session);
}

/// <summary>Raised when an integer sum leaves 64 bits: the VM wraps around, SQL does not.</summary>
internal sealed class SqlOverflowException : Exception;

/// <summary>What asks for the rows: a result that runs no script while it reads, or a loop.</summary>
internal enum SqlUse { Loop, Whole }

internal enum SqlResult { Count, Any, Sum }
