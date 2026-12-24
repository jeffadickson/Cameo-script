using System.Runtime.InteropServices;
using System.Text;
using Cameo;
using Cameo.Runtime;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;
using Xunit;
using static Cameo.Runtime.Stdlib.SqliteNative;

namespace Cameo.Tests;

/// <summary>Runs alone, because one test measures the heap of the process.</summary>
[CollectionDefinition("alone", DisableParallelization = true)]
public sealed class AloneCollection;

/// <summary>Queries: laziness, translation to SQL, files, limits. The central test compares the SQL route with the in-memory route on random data and random queries.</summary>
[Collection("alone")]
public sealed class QuerySqlTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cameo-query-").FullName;
    public void Dispose() => Directory.Delete(_dir, true); // fails on Windows when a connection was left open

    // ------------------------------------------------------------------ helpers

    private string Make(string name, params string[] sql)
    {
        string path = Path.Combine(_dir, name);
        Assert.Equal(Ok, sqlite3_open_v2(Encoding.UTF8.GetBytes(path + "\0"), out IntPtr db, 2 | 4, IntPtr.Zero));
        try
        {
            foreach (string s in sql)
            {
                byte[] text = Encoding.UTF8.GetBytes(s + "\0");
                GCHandle pin = GCHandle.Alloc(text, GCHandleType.Pinned);
                try
                {
                    Assert.True(sqlite3_prepare_v2(db, pin.AddrOfPinnedObject(), -1, out IntPtr st, out _) == Ok, s + ": " + Marshal.PtrToStringUTF8(sqlite3_errmsg(db)));
                    int code;
                    while ((code = sqlite3_step(st)) == Row) { }
                    sqlite3_finalize(st);
                    Assert.True(code == Done, s + ": " + Marshal.PtrToStringUTF8(sqlite3_errmsg(db)));
                }
                finally { pin.Free(); }
            }
        }
        finally { sqlite3_close_v2(db); }
        return path;
    }

    private CameoEngine Engine(bool check = false) =>
        new(new CameoRuntimeOptions { TypeCheck = check, AllowDatabase = true, DatabaseFiles = new FilePolicy([new FileRule(_dir)]) });

    private static string Escape(string path) => path.Replace('\\', '/');

    /// <summary>A value with its exact type and bits, or the message of the error.</summary>
    private const string Show = """
        fn show(v: any) {
            if math.type(v) == "float" { return string.format("%a", v) }
            if type(v) == "table" {
                let parts = {}
                for k, x in pairs(v) { table.insert(parts, tostring(k) .. "=" .. show(x)) }
                return "{" .. table.concat(parts, ",") .. "}"
            }
            return type(v) .. ":" .. tostring(v)
        }
        fn all(f: any) {
            let v = f()
            if type(v) != "userdata" { return show(v) }
            let out = {}
            for x in v { table.insert(out, show(x)) }
            return table.concat(out, ";")
        }
        fn run(f: any) {
            let ok, v = pcall(all, f)
            return if ok { v } else { "error " .. tostring(v) }
        }

        """;

    private static string Text(Value v) => v.ToText();
    private static string Strip(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"^error [^ ]*?:\d+: ", "error "); // the position in the script

    // ------------------------------------------------------------------ the two routes agree

    private static string Literal(Random r) => r.Next(14) switch
    {
        0 => "NULL", 1 => "0", 2 => "1", 3 => "2", 4 => "-3", 5 => "1.0", 6 => "2.5", 7 => "'1'", 8 => "'abc'", 9 => "'Abc'", 10 => "''", 11 => "9007199254740993", 12 => "'é'",
        _ => r.Next(6) switch { 0 => "x'616263'", 1 => "9e999", 2 => "-9e999", 3 => "9223372036854775807", 4 => "-0.0", _ => "'2'" },
    };

    // Column kinds from tame to wild, so that some queries translate and others must not.
    private (string Type, Func<Random, string> Value)[] Columns(Random r) => [.. Enumerable.Range(0, 5).Select(_ => (_tame ? r.Next(4) switch { 0 => 0, 1 => 9, 2 => 10, _ => 0 } : r.Next(9)) switch
    {
        9 => ("INTEGER NOT NULL", q => q.Next(-1000000, 1000000).ToString()),
        10 => ("INT", q => q.Next(0, 9).ToString()),
        0 => ("INTEGER NOT NULL", (Func<Random, string>)(q => q.Next(-3, 5).ToString())),
        1 => ("INTEGER", q => q.Next(4) == 0 ? "NULL" : q.Next(-3, 5).ToString()),
        2 => ("TEXT NOT NULL", q => q.Next(5) switch { 0 => "'a'", 1 => "'B'", 2 => "'b'", 3 => "'é'", _ => "'10'" }),
        3 => ("TEXT COLLATE NOCASE", q => q.Next(5) switch { 0 => "'a'", 1 => "'A'", 2 => "'b'", 3 => "NULL", _ => "'9'" }),
        4 => ("REAL", q => q.Next(5) switch { 0 => "0.5", 1 => "-0.0", 2 => "1", 3 => "2.25", _ => "-1e300" }),
        5 => ("INTEGER", Literal), 6 => ("TEXT", Literal), 7 => ("REAL", Literal), _ => ("", Literal),
    })];

    // In half of the rounds all columns are integers without gaps, so that few queries fail and long ones become SQL.
    private bool _tame;
    private string Constant(Random r) => _tame ? r.Next(5) switch { 0 => "0", 1 => "2.5", 2 => "cap", _ => r.Next(-9, 1000).ToString() } : r.Next(14) switch
    {
        0 => "nil", 1 => "0", 2 => "1", 3 => "2", 4 => "-1", 5 => "1.0", 6 => "0.5", 7 => "\"a\"", 8 => "\"b\"", 9 => "\"1\"", 10 => "\"\"", 11 => "cap", 12 => "capText", _ => "9007199254740993",
    };
    private string Scalar(Random r, int depth, string v = "r")
    {
        if (depth == 0 || r.Next(3) == 0) return r.Next(4) == 0 ? Constant(r) : $"{v}.{(char)('a' + r.Next(5))}";
        return r.Next(_tame ? 7 : 9) switch
        {
            0 => $"({Scalar(r, depth - 1, v)} + {Scalar(r, depth - 1, v)})", 1 => $"({Scalar(r, depth - 1, v)} * {Scalar(r, depth - 1, v)})", 2 => $"({Scalar(r, depth - 1, v)} - {Scalar(r, depth - 1, v)})",
            3 => $"({Scalar(r, depth - 1, v)} / {(r.Next(2) == 0 ? "2" : Scalar(r, depth - 1, v))})", 4 => $"(-({Scalar(r, depth - 1, v)}))", 5 => $"({Scalar(r, depth - 1, v)} ?? {Constant(r)})",
            6 => $"(if {Test(r, depth - 1, v)} {{ {Scalar(r, depth - 1, v)} }} else {{ {Scalar(r, depth - 1, v)} }})", 7 => Test(r, depth - 1, v), _ => $"{v}.id",
        };
    }
    private string Test(Random r, int depth, string v = "r")
    {
        string x = $"{v}.{(char)('a' + r.Next(5))}";
        if (depth > 0 && r.Next(2) == 0)
            return r.Next(4) switch { 0 => $"({Test(r, depth - 1, v)} && {Test(r, depth - 1, v)})", 1 => $"({Test(r, depth - 1, v)} || {Test(r, depth - 1, v)})", 2 => $"!({Test(r, depth - 1, v)})", _ => $"({x} != nil && {x} {(r.Next(2) == 0 ? "<" : ">=")} {Constant(r)})" };
        return r.Next(8) switch
        {
            0 => $"({x} == nil)", 1 => $"({x} != {Constant(r)})", 2 => $"({x} < {Scalar(r, 0, v)})", 3 => $"({x} >= {Constant(r)})", 4 => $"({x} in [1, 2.5, \"a\", \"1\"])", 5 => $"({x})", 6 => $"({x} == {v}.{(char)('a' + r.Next(5))})", _ => $"({x} == {Constant(r)})",
        };
    }

    private (string Chain, string Result) Query(Random r, string source)
    {
        var q = new StringBuilder(source);
        bool rows = true;
        for (int i = r.Next(1, 5); i > 0; i--)
        {
            string item = rows ? "r" : "s";
            string Expr(int d) => rows ? Scalar(r, d) : r.Next(2) == 0 ? "r" : "(r ?? 0)";
            string Cond() => rows ? Test(r, 2) : r.Next(3) switch { 0 => "(r == 1)", 1 => "(r != \"a\")", _ => "r" };
            switch (r.Next(12))
            {
                case 0 or 1 or 2: q.Append($".where((r) => {Cond()})"); break;
                case 3 when rows: q.Append($".select((r) => ({{ id = r.id, a = {Scalar(r, 1)}, b = {Scalar(r, 2)}, c = r.c, d = r.d, e = r.e }}))"); break;
                case 4 when rows: q.Append($".select((r) => {Scalar(r, 1)})"); rows = false; break;
                case 5 or 6: q.Append($".{(r.Next(2) == 0 ? "orderBy" : "orderByDescending")}((r) => {Expr(1)})"); if (r.Next(2) == 0) q.Append($".{(r.Next(2) == 0 ? "thenBy" : "thenByDescending")}((r) => {Expr(0)})"); break;
                case 7: q.Append($".take({r.Next(0, 12)})"); break;
                case 8: q.Append($".skip({r.Next(0, 6)})"); break;
                case 9: q.Append(".reverse()"); break;
                case 10: q.Append(r.Next(2) == 0 && rows ? $".distinct((r) => {Scalar(r, 1)})" : ".distinct()"); break;
                case 11 when rows:
                    string inner = "Query.from(g.items)" + (r.Next(2) == 0 ? $".where((o) => {Test(r, 1, "o")})" : "");
                    q.Append($".groupBy((r) => {Scalar(r, 1)}).select((g) => ({{ id = #g.items, a = g.key, b = {inner}.sum((o) => o.{(char)('a' + r.Next(5))}), c = {inner}.count(), d = {inner}.select((o) => o.{(char)('a' + r.Next(5))}).{(r.Next(2) == 0 ? "min" : "max")}(), e = table.count(g.items, (o) => {Test(r, 0, "o")}) }}))");
                    break;
            }
        }
        string f = rows ? $"(r) => {Scalar(r, 1)}" : "";
        return (q.ToString(), r.Next(12) switch
        {
            0 => ".count()", 1 => ".any()", 2 => ".first()", 3 => ".last()", 4 => $".sum({f})", 5 => $".min({f})", 6 => $".max({f})", 7 when rows => $".all((r) => {Test(r, 1)})", 8 when rows => $".last((r) => {Test(r, 1)})", 9 when rows => $".count((r) => {Test(r, 1)})", _ => "",
        });
    }

    [Fact]
    public void Sql_and_memory_give_identical_results_on_random_data_and_queries()
    {
        int seed = int.TryParse(Environment.GetEnvironmentVariable("CAMEO_QUERY_SEED"), out int s0) ? s0 : 20260101, rounds = int.TryParse(Environment.GetEnvironmentVariable("CAMEO_QUERY_ROUNDS"), out int n) ? n : 60;
        int whole = 0, part = 0, none = 0, total = 0, errors = 0;
        for (int round = 0; round < rounds; round++)
        {
            var r = new Random(seed + round);
            _tame = round % 2 == 1;
            var sql = new List<string>();
            foreach (string t in (string[])["t", "u"])
            {
                var columns = Columns(r);
                bool keyed = r.Next(5) == 0;
                sql.Add($"CREATE TABLE {t}(id INTEGER {(keyed ? "NOT NULL PRIMARY KEY DESC" : "PRIMARY KEY")}, {string.Join(", ", columns.Select((c, i) => $"{(char)('a' + i)} {c.Type}"))}){(keyed ? " WITHOUT ROWID" : "")}");
                foreach (int i in Enumerable.Range(1, r.Next(0, 30)).OrderBy(_ => r.Next())) sql.Add($"INSERT INTO {t} VALUES({i}, {string.Join(", ", columns.Select(c => c.Value(r)))})");
                for (int i = 0; i < 5; i++) if (r.Next(3) == 0) sql.Add($"CREATE INDEX {t}{i} ON {t}({(char)('a' + i)})");
            }
            string file = Escape(Make($"r{round}.db", [.. sql]));
            var text = new StringBuilder(Show).Append($"let d = db.sqlite(\"{file}\").open()\nlet cap = 1\nlet capText = \"b\"\nlet out = {{}}\n");
            var queries = new List<string>();
            for (int i = 0; i < 40; i++)
            {
                string source = r.Next(6) switch
                {
                    0 => "d.query(\"SELECT * FROM t WHERE id > ? ORDER BY b\", [2])@",
                    1 => $"d.table(\"t\")@.join(d.table(\"u\")@, (l) => l.{(char)('a' + r.Next(5))}, (o) => o.{(char)('a' + r.Next(5))}, (l, o) => ({{ id = l.id, a = l.a, b = o.b, c = o.id, d = l.d, e = o.e }}))",
                    2 => "d.query(\"SELECT id, a, b, c, d, e FROM t\")@",
                    _ => "d.table(\"t\")@",
                };
                var (chain, end) = Query(r, source);
                string q = chain + end, plain = q.Replace("@", "");
                queries.Add(plain);
                text.Append($"table.insert(out, run(() => {plain}))\ntable.insert(out, run(() => {q.Replace("@", ".inMemory()")}))\ntable.insert(out, run(() => {chain.Replace("@", "")}.explain()))\n");
            }
            text.Append("d.close()\nreturn out");
            using CameoEngine engine = Engine();
            Table result = engine.RunString(text.ToString())[0].AsTable;
            for (int i = 0; i < queries.Count; i++)
            {
                string a = Strip(Text(result.GetInt(i * 3 + 1))), b = Strip(Text(result.GetInt(i * 3 + 2))), how = Text(result.GetInt(i * 3 + 3));
                Assert.True(a == b, $"seed {seed + round}\n{string.Join("\n", sql)}\n{queries[i]}\nSQL route: {a}\nin memory: {b}\n{how}");
                total++;
                if (a.StartsWith("error")) errors++;
                if (how.Contains("in memory: nothing")) whole++; else if (how.Contains(" AS t0 WHERE") || how.Contains("GROUP BY")) part++; else none++;
            }
        }
        // The test means little if everything falls back or everything fails.
        Assert.True(whole > total / 5, $"{whole} of {total} queries were one statement ({part} partly, {none} not, {errors} errors)");
        Console.WriteLine($"{total} random queries: {whole} one statement, {part} partly, {none} in memory, {errors} errors in both routes");
    }

    // ------------------------------------------------------------------ laziness

    private string Run(string script, bool check = false) { using CameoEngine e = Engine(check); return Text(e.RunString(script)[0]); }

    [Fact]
    public void Callbacks_run_when_rows_are_pulled_and_only_as_often_as_needed()
    {
        Assert.Equal("made|w1 w2 s2 |2|w1 w2 s2 w3 w4 s4 |w1 w2 ", Run("""
            var log = ""
            let q = Query.from([1, 2, 3, 4]).where((x) => { log = log .. "w" .. x .. " "; return x % 2 == 0 }).select((x) => { log = log .. "s" .. x .. " "; return x })
            let made = if log == "" { "made" } else { log }
            let first = q.first()
            let one = log
            log = ""
            q.toList()
            let all = log
            log = ""
            q.any()
            return made .. "|" .. one .. "|" .. first .. "|" .. all .. "|" .. string.sub(log, 1, 6)
            """));
        // A copy of the list is made at once; every result reads it again.
        Assert.Equal("3 3 false", Run("let l = [1, 2, 3]\nlet q = Query.from(l)\nl.push(4)\nreturn q.count() .. \" \" .. #q .. \" \" .. tostring(q.contains(4))"));
        Assert.Equal("1000000000 7", Run("return Query.range(1, 1000000000).count() .. \" \" .. Query.range(7, 1000000000).first()"));
        Assert.Equal("Query(2 items) Query", Run("return tostring(Query.from([1, 2, 3]).take(2)) .. \" \" .. tostring(Query.from([1]).where((x) => true))"));
    }

    [Fact]
    public void ThenBy_and_join_work_in_memory()
    {
        Assert.Equal("b1 a1 b2 a2 ", Run("var s = \"\"\nfor x in Query.from([{n=\"a\",k=2},{n=\"b\",k=2},{n=\"a\",k=1},{n=\"b\",k=1}]).orderBy((x) => x.k).thenByDescending((x) => x.n) { s = s .. x.n .. x.k .. \" \" }\nreturn s"));
        Assert.Equal("1x 1y 2z ", Run("var s = \"\"\nfor x in Query.from([1, 2, 3]).join([{k=1,v=\"x\"},{k=2,v=\"z\"},{k=1.0,v=\"y\"},{v=\"none\"}], (a) => a, (b) => b.k, (a, b) => a .. b.v) { s = s .. x .. \" \" }\nreturn s"));
        Assert.Contains("must directly follow orderBy", Run("let ok, e = pcall(() => Query.from([1]).thenBy((x) => x))\nreturn tostring(e)"));
    }

    // ------------------------------------------------------------------ SQL

    private string Shop() => Escape(Make("shop.db",
        "CREATE TABLE customers(id INTEGER PRIMARY KEY, name TEXT NOT NULL, country TEXT) STRICT", "CREATE TABLE orders(id INTEGER PRIMARY KEY, customer INTEGER NOT NULL, cents INTEGER NOT NULL, rate REAL) STRICT",
        "INSERT INTO customers VALUES(1, 'Ann', 'DE'), (2, 'Bob', NULL), (3, 'Robert''); DROP TABLE orders;--', 'DE'), (4, 'x\" OR 1=1 --', 'US')",
        "INSERT INTO orders VALUES(1, 1, 500, 0.1), (2, 1, 250, 0.2), (3, 2, 100, 0.3), (4, 3, 900, NULL)"));

    private const string Records = """
        record Customer { id: integer, name: string, country?: string }
        record Order { id: integer, customer: integer, cents: integer, rate?: number }

        """;

    [Fact]
    public void A_checked_program_gets_one_statement_with_bound_values()
    {
        string sql = Run(Records + $$"""
            let d = db.sqlite("{{Shop()}}")
            let least = 200
            return d.table<Order>("orders").where((o) => o.cents > least).join(d.table<Customer>("customers"), (o) => o.customer, (c) => c.id, (o, c) => ({ name = c.name, country = c.country, cents = o.cents }))
                .where((r) => r.country == "DE").groupBy((r) => r.name).select((g) => ({ name = g.key, n = #g.items, cents = Query.from(g.items).sum((r) => r.cents) }))
                .orderByDescending((r) => r.cents).take(5).explain()
            """, check: true);
        Assert.Contains("in memory: nothing", sql);
        Assert.Contains("GROUP BY", sql); Assert.Contains("JOIN \"customers\"", sql);
        Assert.Contains("?1 = 200", sql);
        Assert.DoesNotContain("200)", sql.Split('\n')[0]);
        Assert.DoesNotContain("'DE'", sql.Split('\n')[0]);
        Assert.DoesNotContain("checked first", sql); // the declarations say enough
    }

    [Fact]
    public void Text_from_data_and_names_is_never_part_of_the_statement()
    {
        string file = Shop();
        string[] attacks = ["' OR '1'='1", "'; DROP TABLE orders; --", "x\" OR 1=1 --", "Robert'); DROP TABLE orders;--", "?1", "\u0001" + "0\u0002", "%", "\\"];
        foreach (string a in attacks)
        {
            string lua = string.Concat(Encoding.UTF8.GetBytes(a).Select(b => $"\\x{b:X2}"));
            string got = Run($$"""
                let d = db.sqlite("{{file}}")
                let name = "{{lua}}"
                let q = d.table("customers").where((c) => c.name == name)
                assert(q.count() == q.inMemory().count())
                assert(q.count() == d.query("select * from customers where name = ?", [name]).count())
                assert(!string.find(string.gsub(q.explain(), "values:.*", ""), name, 1, true) || name == "?1")
                let ok, e = pcall(() => d.table(name).toList())
                assert(!ok && e.kind == "invalid", tostring(e))
                return q.count() .. " " .. d.table("orders").count()
                """);
            Assert.EndsWith(" 4", got);
            Assert.StartsWith(a is "x\" OR 1=1 --" or "Robert'); DROP TABLE orders;--" ? "1" : "0", got);
        }
        // A hostile schema: names are quoted wherever they appear.
        string odd = Escape(Make("odd.db", "CREATE TABLE \"a\"\"; DROP TABLE x; --\"(\"b\"\" OR 1=1\" INTEGER, \"select\" TEXT, \"rowid\" INT)", "INSERT INTO \"a\"\"; DROP TABLE x; --\" VALUES(1, 'x', 9), (2, 'y', 8)"));
        Assert.Equal("1 y", Run($$"""
            let t = db.sqlite("{{odd}}").table("a\"; DROP TABLE x; --")
            assert(string.find(t.where((r) => r["b\" OR 1=1"] == 1).explain(), "in memory: nothing", 1, true))
            return t.where((r) => r["b\" OR 1=1"] == 1).count() .. " " .. t.orderBy((r) => r.rowid).first()["select"]
            """));
    }

    [Theory]
    [InlineData("delete from orders", "only SELECT")] // refused by the authorizer or as a statement without rows
    [InlineData("select 1; select 2", "only one statement")]
    [InlineData("attach 'other.db' as o", "")]
    [InlineData("pragma journal_mode = delete", "")]
    [InlineData("select * from orders where id = ?", "1 '?' but 0 values")]
    [InlineData("select * from orders where id = ?1", "plain ?")]
    [InlineData("select nme from customers", "did you mean 'name'")]
    [InlineData("select * from order", "")]
    [InlineData("", "")]
    public void Only_a_single_select_can_be_given_as_text(string sql, string expected)
    {
        string got = Run($"let l, e = db.sqlite(\"{Shop()}\").query(\"{sql}\").tryList()\nreturn if l == nil {{ tostring(e) }} else {{ \"rows\" }}");
        Assert.StartsWith("DbError(", got);
        Assert.Contains(expected == "only SELECT" ? "" : expected, got);
        Assert.Equal("4", Run($"return db.sqlite(\"{Shop2()}\").table(\"orders\").count() .. \"\""));
    }
    private string Shop2() => Escape(Path.Combine(_dir, "shop.db"));

    [Fact]
    public void Failures_are_errors_with_a_hint_whichever_way_the_steps_run()
    {
        string d = $"db.sqlite(\"{Shop()}\")";
        foreach (string way in (string[])["", ".inMemory()"])
        {
            Assert.Equal($"DbError(invalid): table customers has no column 'nmae', did you mean 'name'?", Run($"let l, e = {d}.table(\"customers\"){way}.where((c) => c.nmae == \"x\").tryList()\nreturn tostring(e)"));
            Assert.Contains("did you mean 'name'", Run($"let l, e = {d}.table(\"customers\"){way}.where((c) => {{ let n = 1; return c.Name == \"x\" }}).select((c) => string.upper(c.Name)).tryList()\nreturn tostring(e)"));
            Assert.Contains("did you mean 'customers'", Run($"let l, e = {d}.table(\"custmers\"){way}.tryList()\nreturn tostring(e)"));
            Assert.Contains("attempt to compare", Run($"let ok, e = pcall(() => {d}.table(\"customers\"){way}.where((c) => c.country < \"E\").toList())\nreturn tostring(e)"));
        }
        File.WriteAllText(Path.Combine(_dir, "text.db"), new string('x', 5000));
        Assert.Contains("is not a SQLite database", Run($"let ok, e = db.sqlite(\"{Escape(_dir)}/text.db\").check()\nreturn tostring(e)"));
        Assert.Contains("did you mean 'shop.db'", Run($"let ok, e = db.sqlite(\"{Escape(_dir)}/shp.db\").check()\nreturn tostring(e)"));
        Assert.Contains("is a folder", Run($"let ok, e = db.sqlite(\"{Escape(_dir)}\").check()\nreturn tostring(e)"));
        Assert.Contains("not_found", Run($"let ok, e = pcall(() => db.sqlite(\"{Escape(_dir)}/none/x.db\").table(\"t\").count())\nreturn e.kind"));
    }

    [Fact]
    public void The_host_decides_which_files_open()
    {
        string file = Shop();
        using (var e = new CameoEngine(new CameoRuntimeOptions { TypeCheck = false })) Assert.Contains("permission_denied", Text(e.RunString($"let ok, e = db.sqlite(\"{file}\").check()\nreturn e.kind")[0]));
        // Without a rule only files under the working directory and the script's folder.
        using (var e = new CameoEngine(new CameoRuntimeOptions { TypeCheck = false, AllowDatabase = true })) Assert.Contains("only files under the project folder", Text(e.RunString($"let ok, e = db.sqlite(\"{file}\").check()\nreturn tostring(e)")[0]));
        using (var e = new CameoEngine(new CameoRuntimeOptions { TypeCheck = false, AllowDatabase = true })) { e.State.ProjectFolder = _dir; Assert.Equal("4", Text(e.RunString($"return tostring(db.sqlite(\"{file}\").table(\"orders\").count())")[0])); }
        // Relative paths start where the host says, and cannot leave the allowed folder.
        using (var e = new CameoEngine(new CameoRuntimeOptions { TypeCheck = false, AllowDatabase = true, DatabaseFiles = new([new FileRule(_dir)]) }))
        {
            e.State.BaseFolder = _dir;
            File.WriteAllText(Path.Combine(_dir, "one.csv"), "a\n1\n");
            Assert.Equal("4 1 permission_denied", Text(e.RunString("let ok, no = db.sqlite(\"../shop.db\").check()\nreturn db.sqlite(\"shop.db\").table(\"orders\").count() .. \" \" .. Query.csv(\"one.csv\").count() .. \" \" .. no.kind")[0]));
        }
        // The general file policy counts too.
        using (var e = new CameoEngine(new CameoRuntimeOptions { TypeCheck = false, AllowDatabase = true, FilePolicy = FilePolicy.DenyAll, DatabaseFiles = new([new FileRule(_dir)]) })) Assert.Contains("permission_denied", Text(e.RunString($"let ok, e = db.sqlite(\"{file}\").check()\nreturn e.kind")[0]));
        Assert.Contains("permission_denied", Run($"let ok, e = db.sqlite(\"{Escape(_dir)}/../x.db\").check()\nreturn e.kind"));
    }

    [Fact]
    public void The_file_is_closed_when_a_query_ends_however_it_ends()
    {
        string file = Shop();
        using CameoEngine e = Engine(check: true);
        void Closed(string what, string body)
        {
            e.TryRunString(Records + $"let d = db.sqlite(\"{file}\")\nlet orders = d.table<Order>(\"orders\")\n" + body);
            Assert.True(e.State.OpenDatabases is null or { Count: 0 }, what);
            File.Move(file, file + "x"); File.Move(file + "x", file); // Windows refuses this for an open file
        }
        Closed("all rows", "for o in orders { let x = o.id }");
        Closed("break", "for o in orders { if o.id == 2 { break } }");
        Closed("break from an inner loop", "outer: for o in orders { for p in orders { if p.id == 2 { break outer } } }");
        Closed("return", "fn f(): integer { for i, o in orders { if o.id == 2 { return i } }\nreturn 0 }\nf()");
        Closed("error in the loop", "for o in orders { error(\"stop\") }");
        Closed("error in a callback", "orders.where((o) => { error(\"stop\")\nreturn true }).toList()");
        Closed("first", "orders.where((o) => o.id > 1).first()");
        Closed("bad table", "d.table<Order>(\"nothing\").toList()");
        Closed("host reads a part", "orders.any()");
        LuaQuery q = (LuaQuery)e.RunString(Records + $"return db.sqlite(\"{file}\").table<Order>(\"orders\")")[0].O!;
        foreach (Value _ in q.Rows()) break;
        Closed("host stops early", "");
        // open() keeps it until close()
        e.RunString($"let d = db.sqlite(\"{file}\").open()\nd.table<any>(\"orders\").count()\nreturn d");
        Assert.Single(e.State.OpenDatabases!);
    }

    [Fact]
    public void A_locked_database_is_an_error_and_a_reader_sees_one_state()
    {
        string file = Shop();
        Assert.Equal(Ok, sqlite3_open_v2(Encoding.UTF8.GetBytes(file + "\0"), out IntPtr db, 2, IntPtr.Zero));
        void Exec(string s) { byte[] t = Encoding.UTF8.GetBytes(s + "\0"); GCHandle pin = GCHandle.Alloc(t, GCHandleType.Pinned); sqlite3_prepare_v2(db, pin.AddrOfPinnedObject(), -1, out IntPtr st, out _); sqlite3_step(st); sqlite3_finalize(st); pin.Free(); }
        try
        {
            Exec("BEGIN EXCLUSIVE");
            Assert.Equal("locked", Run($"let l, e = db.sqlite(\"{file}\").table(\"orders\").tryList()\nreturn e.kind"));
            Exec("COMMIT");
            Exec("PRAGMA journal_mode = WAL");
            using CameoEngine e = Engine();
            int inserted = 0;
            e.State.Globals.SetStr("write", Value.FromFunction((ref CallContext c) => { Exec($"INSERT INTO orders VALUES({100 + inserted++}, 1, 1, NULL)"); return c.Return(); }, "write"));
            // Rows added while a query runs belong to the next query.
            Assert.Equal("4 4 5", Text(e.RunString($"let d = db.sqlite(\"{file}\")\nvar n = 0\nvar inside = 0\nfor o in d.table(\"orders\") {{ if n == 0 {{ write() }}\nn = n + 1\ninside = d.table(\"orders\").count() }}\nlet after = d.table(\"orders\").count()\nreturn n .. \" \" .. inside .. \" \" .. after")[0]));
        }
        finally { sqlite3_close_v2(db); }
    }

    [Fact]
    public void What_a_condition_captures_is_read_like_in_memory()
    {
        string d = $"let d = db.sqlite(\"{Shop()}\")\nlet o = d.table(\"orders\")\n";
        // The limit changes in the loop: the callback would see it, so the condition stays in memory.
        foreach (string way in (string[])["", ".inMemory()"])
            Assert.Equal("1 4 ", Run(d + $"var least = 200\nvar s = \"\"\nfor r in o{way}.where((r) => r.cents > least) {{ s = s .. r.id .. \" \"\nleast = 600 }}\nreturn s"));
        // For toList nothing can change it.
        Assert.Contains("in memory: nothing", Run(d + "var least = 200\nleast = 300\nreturn o.where((r) => r.cents > least).explain()"));
        // A field of a loop variable, the usual case: one statement per customer.
        Assert.Equal("Ann=750 Bob=100 ", Run(d + "var s = \"\"\nfor c in d.table(\"customers\").where((c) => c.id < 3) { s = s .. c.name .. \"=\" .. o.where((r) => r.customer == c.id).sum((r) => r.cents) .. \" \" }\nreturn s"));
        Assert.Equal("0 4", Run(d + "let nan = 0/0\nreturn o.where((r) => r.rate == nan).count() .. \" \" .. o.where((r) => r.rate != nan).count()"));
    }

    [Fact]
    public void A_sum_beyond_64_bits_wraps_as_in_memory()
    {
        string file = Escape(Make("big.db", "CREATE TABLE t(id INTEGER PRIMARY KEY, g INTEGER NOT NULL, x INTEGER NOT NULL) STRICT", "INSERT INTO t VALUES(1, 1, 5), (2, 2, 9223372036854775807), (3, 2, 9223372036854775807), (4, 3, 7)"));
        Assert.Equal("10 1=5 2=-2 3=7 ", Run($"let t = db.sqlite(\"{file}\").table(\"t\")\nvar s = t.sum((r) => r.x) .. \" \"\nfor g in t.groupBy((r) => r.g).select((g) => ({{ k = g.key, x = Query.from(g.items).sum((r) => r.x) }})).orderBy((g) => g.k) {{ s = s .. g.k .. \"=\" .. g.x .. \" \" }}\nreturn s"));
    }

    [Fact]
    public void Explain_says_why_a_step_stays_in_memory()
    {
        string d = $"let o = db.sqlite(\"{Shop()}\").table(\"orders\")\n";
        Assert.Contains("because of select: a call\nin memory: select, take(3)", Run(d + "return o.where((r) => r.cents > 1).select((r) => string.rep(\"x\", r.id)).take(3).explain()"));
        Assert.Contains("because of where: >: column rate is not always a number or text (it holds NULL)", Run(d + "return o.where((r) => r.rate > 1).explain()"));
        Assert.Contains("the items of the groups are needed", Run(d + "return o.groupBy((r) => r.customer).explain()"));
        Assert.Contains("SQL adds real numbers in another order", Run(d + "return o.where((r) => r.rate != nil).groupBy((r) => r.customer).select((g) => ({ s = Query.from(g.items).sum((r) => r.rate) })).explain()"));
        Assert.Equal("source: 3 items\nin memory: where, take(1)\n", Run("return Query.from([1, 2, 3]).where((x) => true).take(1).explain()"));
    }

    // ------------------------------------------------------------------ size

    [Fact]
    public void A_hundred_thousand_rows_stream_in_flat_memory()
    {
        string file = Escape(Make("large.db", "CREATE TABLE t(id INTEGER PRIMARY KEY, g INTEGER NOT NULL, x INTEGER NOT NULL, s TEXT NOT NULL) STRICT",
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 100000) INSERT INTO t SELECT i, i % 97, i * 7 % 1000, 'some text that takes space in memory ' || i FROM n"));
        using CameoEngine e = Engine();
        long most = 0, low = 0;
        e.State.Globals.SetStr("look", Value.FromFunction((ref CallContext c) => { long now = GC.GetTotalMemory(true); if (low == 0) low = now; most = Math.Max(most, now); return c.Return(); }, "look"));
        string body = $"let t = db.sqlite(\"{file}\").table(\"t\")\nvar n = 0\nvar sum = 0\nfor r in WHAT {{ n = n + 1\nsum = sum + r.x\nif n % 10000 == 1 {{ look() }} }}\nreturn n .. \" \" .. sum";
        string expected = $"100000 {Enumerable.Range(1, 100000).Sum(i => (long)(i * 7 % 1000))}";
        foreach (string what in (string[])["t", "t.where((r) => string.len(r.s) > 1)", "t.where((r) => r.x >= 0).orderBy((r) => r.s)"])
        {
            most = low = 0;
            Assert.Equal(expected, Text(e.RunString(body.Replace("WHAT", what))[0]));
            Assert.True(most - low < 2_000_000, $"{what}: grew by {most - low} bytes while reading 100000 rows of about 15 MB");
        }
    }

    // ------------------------------------------------------------------ files

    [Fact]
    public void Csv_and_json_files_stream_the_same_rows_as_the_decoders()
    {
        var gen = new Random(7);
        string[] cells = ["", "a", "é", "\"q\"\"x\"", "\"a,b\"", "\"two\nlines\"", " space ", "1.5"];
        for (int round = 0; round < 300; round++)
        {
            string csv = (gen.Next(4) == 0 ? "\uFEFF" : "") + "a,b,c" + (gen.Next(2) == 0 ? "\n" : "\r\n") + string.Concat(Enumerable.Range(0, gen.Next(0, 6)).Select(_ => string.Join(",", Enumerable.Range(0, gen.Next(1, gen.Next(20) == 0 ? 5 : 4)).Select(_ => cells[gen.Next(cells.Length)])) + (gen.Next(5) == 0 ? "\n\n" : gen.Next(2) == 0 ? "\r\n" : "\n")));
            if (gen.Next(15) == 0) csv += "\"open";
            string path = Escape(Path.Combine(_dir, "d.csv"));
            File.WriteAllText(path, csv, new UTF8Encoding(false));
            Assert.Equal("same", Run(Show + $$"""
                let rows, e = csv.load("{{path}}")
                let list = pcall(() => Query.csv("{{path}}").toList())
                let ok, got = pcall(() => Query.csv("{{path}}").toTable())
                if rows == nil { return if !ok { "same" } else { "should fail: " .. tostring(e) } }
                return if ok && show(rows) == show(got) { "same" } else { show(rows) .. " / " .. tostring(got) .. show(got) }
                """));
        }
        string json = Escape(Path.Combine(_dir, "d.json")), lines = Escape(Path.Combine(_dir, "d.jsonl"));
        string[] items = ["{\"a\": [1, 2, {\"x\": \"],}\"}], \"b\": \"q\\\"]\"}", "3", "\"é,]\"", "[[], {}]", "true", "-1.5e3"];
        File.WriteAllText(json, " [\n" + string.Join(" ,\n", items) + "\n] \n");
        File.WriteAllText(lines, string.Join("\n", items) + "\n\n");
        Assert.Equal("same", Run(Show + $"let want = show(json.load(\"{json}\"))\nreturn if want == show(Query.json(\"{json}\").toTable()) && want == show(Query.jsonl(\"{lines}\").toTable()) {{ \"same\" }} else {{ want }}")); 
        foreach (var (text, problem) in ((string, string)[])[("[1, 2", "does not end"), ("{}", "does not hold a list"), ("[1,,2]", ":1:"), ("[1] x", "text after the list"), ("[1}, 2]", ":1:"), ("", "empty")])
        {
            File.WriteAllText(json, text);
            Assert.Contains(problem, Run($"let ok, e = pcall(() => Query.json(\"{json}\").toList())\nassert(!ok)\nreturn tostring(e)"));
        }
        File.WriteAllText(json, "[]");
        Assert.Equal("0", Run($"return Query.json(\"{json}\").count() .. \"\""));
        Assert.Contains("there is no file", Run($"let ok, e = pcall(() => Query.csv(\"{Escape(_dir)}/none.csv\").toList())\nreturn tostring(e)"));
    }

    [Fact]
    public void A_file_query_is_checked_and_closes_its_file()
    {
        string path = Path.Combine(_dir, "n.csv");
        File.WriteAllLines(path, ["n,x", .. Enumerable.Range(1, 5000).Select(i => $"{i},{i % 10}")]);
        Assert.Equal("1 500", Run($"var n = \"\"\nfor r in Query.csv(\"{Escape(path)}\") {{ n = r.n\nbreak }}\nreturn n .. \" \" .. Query.csv(\"{Escape(path)}\").where((r) => r.x == \"3\").count()", check: true));
        File.Delete(path);
    }

    [Fact]
    public void Text_beyond_ASCII_survives_every_route()
    {
        const string word = "Hawaiʻi 🌺";
        string file = Escape(Make("Hawaiʻi 🌺.db", $"CREATE TABLE \"{word}\"(id INTEGER PRIMARY KEY, \"größe ʻ\" TEXT NOT NULL) STRICT", $"INSERT INTO \"{word}\" VALUES(1, '{word}'), (2, 'Hawaii'), (3, '🌺')"));
        string csv = Escape(Path.Combine(_dir, "ʻ🌺.csv")), json = Escape(Path.Combine(_dir, "ʻ🌺.json")), lines = Escape(Path.Combine(_dir, "ʻ🌺.jsonl"));
        File.WriteAllText(csv, $"größe ʻ\n{word}\n\"{word}\"\n"); File.WriteAllText(json, $"[\"{word}\", {{\"größe ʻ\": \"{word}\"}}]"); File.WriteAllText(lines, $"\"{word}\"\n\"\\u02bb\\ud83c\\udf3a\"\n");
        string got = Run($$"""
            let d = db.sqlite("{{file}}")
            let w = "{{word}}"
            let k = "größe ʻ"
            let t = d.table(w)
            let q = t.where((r) => r["größe ʻ"] == w)
            let long = t.orderByDescending((r) => r[k]).select((r) => r[k]).toList()
            assert(q.count() == 1 && q.inMemory().count() == 1)
            assert(string.find(q.explain(), "in memory: nothing", 1, true))
            assert(string.find(q.explain(), "?1 = '" .. w .. "'", 1, true), q.explain())
            assert(d.query("select ? as v", [w]).first().v == w)
            assert(d.tables()[0] == w)
            assert(t.where((r) => r.id == 1).select((r) => ({ [k] = r[k] })).first()[k] == w)
            assert(Query.csv("{{csv}}").where((r) => r[k] == w).count() == 2)
            assert(Query.json("{{json}}").first() == w && Query.json("{{json}}").last()[k] == w)
            assert(Query.jsonl("{{lines}}").first() == w && Query.jsonl("{{lines}}").last() == "ʻ🌺")
            let l, e = d.table("Hawaiʻi").tryList()
            assert(string.find(e.message, "(there are: " .. w .. ")", 1, true), e.message)
            return json.encode(q) .. " " .. long.join(",")
            """);
        Assert.Equal($"[{{\"id\":1,\"größe ʻ\":\"{word}\"}}] 🌺,{word},Hawaii", got);
        // An error that leaves the engine is .NET text.
        var x = Assert.Throws<LuaException>(() => { using CameoEngine e = Engine(); e.RunString($"return db.sqlite(\"{Escape(_dir)}/ʻ🌺no.db\").table(\"t\").count()"); });
        Assert.Contains("ʻ🌺no.db", x.Message);
    }
}
