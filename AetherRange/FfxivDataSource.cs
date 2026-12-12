using Advanced_Combat_Tracker;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

namespace SocialDistance
{
    internal sealed class FfxivDataSource
    {
        private object repository;
        private MethodInfo getPlayerId;
        private MethodInfo getCombatants;
        private MethodInfo getProcess;
        private readonly Dictionary<Type, CombatantReader> readers = new Dictionary<Type, CombatantReader>();

        public string LastError { get; private set; }

        public bool TryConnect()
        {
            try
            {
                var plugin = ActGlobals.oFormActMain.ActPlugins
                    .Select(p => p.pluginObj)
                    .FirstOrDefault(p => p != null &&
                        p.GetType().FullName == "FFXIV_ACT_Plugin.FFXIV_ACT_Plugin");

                if (plugin == null)
                {
                    LastError = "FFXIV_ACT_Plugin is not enabled.";
                    return false;
                }

                var repositoryProperty = plugin.GetType().GetProperty("DataRepository");
                repository = repositoryProperty == null ? null : repositoryProperty.GetValue(plugin, null);
                if (repository == null)
                {
                    LastError = "FFXIV data repository is not ready.";
                    return false;
                }

                var repositoryType = repository.GetType().GetInterfaces()
                    .FirstOrDefault(t => t.FullName == "FFXIV_ACT_Plugin.Common.IDataRepository")
                    ?? repository.GetType();

                getPlayerId = repositoryType.GetMethod("GetCurrentPlayerID");
                getCombatants = repositoryType.GetMethod("GetCombatantList");
                getProcess = repositoryType.GetMethod("GetCurrentFFXIVProcess");

                if (getPlayerId == null || getCombatants == null)
                {
                    LastError = "The installed FFXIV plugin does not expose combatant data.";
                    repository = null;
                    return false;
                }

                readers.Clear();
                LastError = null;
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.GetBaseException().Message;
                repository = null;
                return false;
            }
        }

        public Process GetGameProcess()
        {
            if (repository == null && !TryConnect())
                return null;

            try
            {
                return getProcess == null ? null : getProcess.Invoke(repository, null) as Process;
            }
            catch
            {
                return null;
            }
        }

        public IList<PlayerDistance> ReadPlayers(int maxRows, int maxDistance)
        {
            if (repository == null && !TryConnect())
                return Array.Empty<PlayerDistance>();

            try
            {
                var selfId = Convert.ToUInt32(getPlayerId.Invoke(repository, null));
                var items = getCombatants.Invoke(repository, null) as IEnumerable;
                if (selfId == 0 || items == null)
                    return Array.Empty<PlayerDistance>();

                if (maxRows <= 0) return Array.Empty<PlayerDistance>();

                // The repository can return a single-use enumerable, with self anywhere.
                // Keep only player references for this tick, never the previous frame's actors.
                object self = null;
                var snapshot = new List<object>(Math.Min(512, (items as ICollection)?.Count ?? 0));
                foreach (var item in items)
                {
                    if (item == null) continue;
                    var reader = ReaderFor(item);
                    if (reader.Id(item) == selfId)
                        self = item;
                    else if (reader.Kind(item) == 1)
                        snapshot.Add(item);
                }

                if (self == null || snapshot.Count == 0) return Array.Empty<PlayerDistance>();
                var own = ReaderFor(self);
                var selfX = own.X(self);
                var selfY = own.Y(self);
                var selfZ = own.Z(self);
                var result = new List<PlayerDistance>(Math.Min(maxRows, snapshot.Count));

                foreach (var item in snapshot)
                {
                    var reader = ReaderFor(item);
                    var x = reader.X(item);
                    var y = reader.Y(item);
                    var z = reader.Z(item);
                    var distance = Distance3D(selfX, selfY, selfZ, x, y, z);
                    // Keep the original float comparison (also rejects NaN).
                    if (!(distance <= maxDistance)) continue;
                    var full = result.Count == maxRows;
                    if (full && distance > result[maxRows - 1].Distance) continue;

                    var name = reader.Name(item);
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var position = InsertionIndex(result, distance, name);
                    if (position == maxRows) continue;

                    // Reuse only an evicted row from this tick, never a published row.
                    var row = full ? result[maxRows - 1] : new PlayerDistance();
                    if (full) result.RemoveAt(maxRows - 1);
                    row.Id = reader.Id(item);
                    row.JobId = reader.Job(item);
                    row.Name = name;
                    row.X = x;
                    row.Y = y;
                    row.Z = z;
                    row.Distance = distance;
                    result.Insert(position, row);
                }

                for (var index = 0; index < result.Count; index++)
                {
                    if (index == 0)
                    {
                        result[index].LinkDistance = result[index].Distance;
                        continue;
                    }

                    var previous = result[index - 1];
                    var current = result[index];
                    current.LinkDistance = Distance3D(
                        previous.X, previous.Y, previous.Z,
                        current.X, current.Y, current.Z);
                }

                return result;
            }
            catch (Exception ex)
            {
                LastError = ex.GetBaseException().Message;
                repository = null;
                return Array.Empty<PlayerDistance>();
            }
        }

        // Upper bound preserves source order for names equal under OrdinalIgnoreCase.
        private static int InsertionIndex(List<PlayerDistance> rows, float distance, string name)
        {
            int low = 0, high = rows.Count;
            while (low < high)
            {
                var mid = low + (high - low) / 2;
                var row = rows[mid];
                if (row.Distance < distance || (row.Distance == distance &&
                    StringComparer.OrdinalIgnoreCase.Compare(row.Name, name) <= 0))
                    low = mid + 1;
                else
                    high = mid;
            }
            return low;
        }

        private CombatantReader ReaderFor(object actor)
        {
            var type = actor.GetType();
            CombatantReader reader;
            if (!readers.TryGetValue(type, out reader))
            {
                reader = new CombatantReader(type);
                readers.Add(type, reader);
            }
            return reader;
        }

        // Resolve the plugin's runtime data model once per type. Normal numeric
        // getters avoid boxing; unusual property types retain Convert semantics.
        private sealed class CombatantReader
        {
            internal readonly Func<object, uint> Id;
            internal readonly Func<object, byte> Kind;
            internal readonly Func<object, int> Job;
            internal readonly Func<object, string> Name;
            internal readonly Func<object, float> X, Y, Z;

            internal CombatantReader(Type type)
            {
                Id = Getter<uint>(type, "ID", Convert.ToUInt32);
                Kind = Getter<byte>(type, "type", Convert.ToByte);
                Job = Getter<int>(type, "Job", Convert.ToInt32);
                Name = Getter<string>(type, "Name", Convert.ToString);
                X = Getter<float>(type, "PosX", Convert.ToSingle);
                Y = Getter<float>(type, "PosY", Convert.ToSingle);
                Z = Getter<float>(type, "PosZ", Convert.ToSingle);
            }

            private static Func<object, T> Getter<T>(Type type, string name, Func<object, T> convert)
            {
                var property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (property == null) throw new MissingMemberException(type.FullName, name);
                var item = Expression.Parameter(typeof(object), "actor");
                Expression value = Expression.Property(Expression.Convert(item, type), property);
                if (value.Type != typeof(T))
                {
                    if (value.Type == typeof(byte) && typeof(T) == typeof(int))
                        value = Expression.Convert(value, typeof(int));
                    else
                        value = Expression.Invoke(Expression.Constant(convert), Expression.Convert(value, typeof(object)));
                }
                return Expression.Lambda<Func<object, T>>(value, item).Compile();
            }
        }

        internal static float Distance3D(float ax, float ay, float az, float bx, float by, float bz)
        {
            var dx = ax - bx;
            var dy = ay - by;
            var dz = az - bz;
            return (float)Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        }
    }
}
