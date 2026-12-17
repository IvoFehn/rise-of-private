using System.Data;
using System.Text.Json;
using Npgsql;

public sealed partial class NativeBuildingSpeedups
{
    // Verify is synchronous. Scope-local memoization reuses identical SELECT
    // results while every original command/rule check still executes. No data
    // survives the pass or escapes its connection/transaction. Repeatable-read
    // readers have a stable snapshot; writable/read-committed callers acquire
    // the normal character lock before entering this read-only rule pass.
    [ThreadStatic] private static RuleReads? _ruleReads;
    private static IDisposable BeginRuleReads(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        if(tx.Connection!=db)throw new InvalidOperationException("Same live rule transaction required");
        if(tx.IsolationLevel is not (IsolationLevel.RepeatableRead or IsolationLevel.Serializable))
            Own(db,tx,account,character);
        return new RuleReads(db,tx);
    }
    private sealed class RuleReads:IDisposable
    {
        private readonly NpgsqlConnection _db;
        private readonly NpgsqlTransaction _tx;
        private readonly RuleReads? _prior;
        private readonly Dictionary<string,object?> _values=new(StringComparer.Ordinal);
        public RuleReads(NpgsqlConnection db,NpgsqlTransaction tx)
        {_db=db;_tx=tx;_prior=_ruleReads;_ruleReads=this;}
        public bool Owns(NpgsqlConnection db,NpgsqlTransaction tx)=>ReferenceEquals(db,_db) && ReferenceEquals(tx,_tx);
        public bool CanReuse(string sql)=>sql.StartsWith("SELECT ",StringComparison.Ordinal) &&
            !sql.Contains(" FOR ",StringComparison.OrdinalIgnoreCase) &&
            !sql.Contains("pg_",StringComparison.OrdinalIgnoreCase) && !sql.Contains(';');
        public object? Read(string sql,object[] args,Func<object?> read)
        {
            // Preserve parameter types and exact values, including timestamps.
            var key=sql+"\n"+JsonSerializer.Serialize(args.Select(a=>new{Type=a.GetType().FullName,Value=a}));
            if(_values.TryGetValue(key,out var value))return value;
            value=read();_values.Add(key,value);return value;
        }
        public void Dispose()
        {
            if(!ReferenceEquals(_ruleReads,this))throw new InvalidOperationException("Rule scope disposal order differs");
            _values.Clear();_ruleReads=_prior;
        }
    }
}
