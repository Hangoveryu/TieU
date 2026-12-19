using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TieU.Storage;

public sealed partial class ClipStore
{
  // 2.x 的设置表可以无损保留新键。仅在用户排过序后保存名次，旧版本仍按复制时间展示。
  static string PinKey(long id) => "pin_rank:" + id.ToString(CultureInfo.InvariantCulture);
  bool HasPinOrder() => db.Number("SELECT EXISTS(SELECT 1 FROM settings WHERE key GLOB 'pin_rank:*')") != 0;

  // 未排序、新置顶和无效名次均位于自定义序列前方，组内维持按时间、ID 倒序。
  const string RankSql = """
    coalesce((SELECT CAST(value AS INTEGER) FROM settings
      WHERE key='pin_rank:'||clips.id AND CAST(value AS INTEGER)>0
        AND CAST(CAST(value AS INTEGER) AS TEXT)=value),0)
    """;

  static long PinRank(SqliteConnection connection, long id) =>
    connection.Number("SELECT " + RankSql + " FROM clips WHERE id=@id", ("id", id));

  void SetPinRank(long id, long rank) => SetSetting(PinKey(id), rank.ToString(CultureInfo.InvariantCulture));

  /// <summary>按全局置顶次序移动，筛选隐藏的行之间仍保持原有顺序。</summary>
  public bool MovePinned(long id, long targetId, bool after)
  {
    if (id == targetId) return false;
    using var tx = db.BeginTransaction(deferred: false);
    var pins = new List<(long id, long rank)>();
    using (var cmd = db.Query("SELECT id," + RankSql +
      " AS rank FROM clips WHERE pinned=1 ORDER BY rank,created_at DESC,id DESC"))
    using (var reader = cmd.ExecuteReader())
      while (reader.Read()) pins.Add((reader.GetInt64(0), reader.GetInt64(1)));

    int source = pins.FindIndex(p => p.id == id);
    int target = pins.FindIndex(p => p.id == targetId);
    if (source < 0 || target < 0) return false;
    int destination = target + (after ? 1 : 0) - (source < target ? 1 : 0);
    if (destination == source) return false;
    var moving = pins[source];
    pins.RemoveAt(source);
    pins.Insert(destination, moving);

    // 首次调整时冻结所有置顶的相对次序。日后在相邻名次之间留空，通常只改一行。
    long left = destination == 0 ? 0 : pins[destination - 1].rank;
    long right = destination + 1 == pins.Count ? long.MaxValue : pins[destination + 1].rank;
    if (pins[destination == 0 ? 1 : 0].rank > 0 && right - left > 1)
      SetPinRank(id, left + (right - left) / 2);
    else
    {
      long step = long.MaxValue / (pins.Count + 1L);
      for (int i = 0; i < pins.Count; ++i)
        SetPinRank(pins[i].id, step * (i + 1L));
    }
    tx.Commit();
    return true;
  }
}
