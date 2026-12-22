using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ClaudeTransfer.Core
{
    /// <summary>
    /// Сессии, которые не синхронизируются. Метка лежит на Диске пустым файлом и действует на всех ПК: без неё любой из них загрузил бы сессию снова.
    /// Копия с Диска уходит в корзину, сами сессии на ПК не трогаем.
    /// </summary>
    public partial class CloudSync
    {
        /// <summary>Выключенные сессии по последним данным с Диска. Читать и менять под блокировкой OffAsk: окно и обмен работают одновременно.</summary>
        public HashSet<string> Off = new HashSet<string>();
        /// <summary>Что человек переключил на этом ПК с прошлого обмена: true — выключить.</summary>
        public Dictionary<string, bool> OffAsk = new Dictionary<string, bool>();
        HashSet<string> off = new HashSet<string>(); Dictionary<string, bool> asked = new Dictionary<string, bool>();

        /// <summary>Выполняется до обмена, чтобы выключенная сессия не ушла на Диск даже один раз.</summary>
        void Exclude()
        {
            lock (OffAsk) asked = new Dictionary<string, bool>(OffAsk);
            var all = cloud.List(ct); var marks = all.Where(f => f.Prop("off") != null).ToLookup(f => f.Prop("off"));
            off = new HashSet<string>(marks.Select(g => g.Key));
            foreach (var x in asked)
                if (!x.Value) { foreach (var f in marks[x.Key]) cloud.Trash(f.Id, ct); off.Remove(x.Key); }
                else if (off.Add(x.Key))
                {
                    var t = Path.Combine(tmp, "off"); File.WriteAllBytes(t, new byte[0]);
                    cloud.Upload(null, x.Key + ".off", new Dictionary<string, string> { ["off"] = x.Key }, t, ct);
                }
            // Копию мог успеть отправить и другой ПК, пока не видел метку
            foreach (var f in all.Where(f => f.Prop("rev") != null && off.Contains(f.Prop("unit") ?? ""))) { cloud.Trash(f.Id, ct); rep.Removed++; }
            lock (OffAsk) { Off.Clear(); Off.UnionWith(off); }
        }

        /// <summary>Переключения применены. То, что человек успел нажать за время обмена, остаётся на следующий раз.</summary>
        void Excluded() { lock (OffAsk) foreach (var x in asked) if (OffAsk.TryGetValue(x.Key, out var v) && v == x.Value) OffAsk.Remove(x.Key); }

        Dictionary<string, Unit> Live(Dictionary<string, Unit> all) => all.Where(x => !off.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value);
    }
}
