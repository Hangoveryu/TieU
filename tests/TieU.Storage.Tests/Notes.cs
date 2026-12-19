using System;
using System.IO;
using System.Linq;
using TieU.Storage;

namespace TieU.Storage.Tests;

internal static partial class Program
{
  static void Notes()
  {
    string file = Temp("notes.db");
    string backup = Temp("notes-backup.db");
    const string note = @"发票 AbC%_\";
    const string address = "https://example.invalid/notes";
    var image = Decode(Png(12));
    var query = new ClipQuery { Text = "发票" };
    using (var store = new ClipStore(file))
    {
      long text = store.RecordText("正文", "Editor", Now).Id;
      long photo = store.RecordImage(image, "Shots", Now + 1).Id;
      long link = store.RecordText(address, "Browser", Now + 2).Id;
      long plain = store.RecordText("发票", "Editor", Now + 3).Id;
      Check(store.CountPinned() == 0 && store.Get(text)!.Note == "");
      Check(!store.SetNote(1000, "不存在"));
      foreach (string invalid in new[] { "\u0000", "\u202e", "\u2069", "\u2028", "test\n", "\t", "\ud800", new string('文', 81) })
        Reject<ArgumentException>(() => store.SetNote(text, invalid));
      Reject<ArgumentException>(() => store.SetNote(text, " \u200d "));
      Check(store.SetNote(text, "👨\u200d👦") && store.Get(text)!.Note == "👨\u200d👦");
      Reject<ArgumentException>(() => store.SetSetting("note:1", "不可写入保留键"));
      string maxNote = new string('文', ClipStore.MaxNoteLength - 2) + "📎";
      Check(store.SetNote(text, maxNote) && store.Get(text)!.Note == maxNote);
      Check(store.SetNote(text, "  ") && store.Get(text)!.Note == "");
      Check(store.SetNote(text, "  " + note + " ") && store.SetNote(photo, "发票 图片") && store.SetNote(link, "发票 网址"));
      Check(store.Get(text) is { Text: "正文", Note: note, CreatedAt: Now, Source: "Editor" });
      Check(store.Get(photo) is { Text: null, Note: "发票 图片", Kind: ClipKind.Image });
      Check(store.Get(link) is { Text: address, Note: "发票 网址", Kind: ClipKind.Link });
      foreach (string literal in new[] { "aBc", "%", "_", @"\", @"abc%_\" })
        Check(store.Find(new ClipQuery { Text = literal }).Single().Id == text);
      Check(store.Count(new ClipQuery { Text = "发票", Source = "eDitoR" }) == 2);
      Check(store.Count(new ClipQuery { Text = "发票", Since = Now + 1 }) == 3);
      Check(store.Find(new ClipQuery { Text = "发票", Filter = ClipFilter.Image }).Single().Id == photo);
      Check(store.Find(new ClipQuery { Text = "发票", Filter = ClipFilter.Link }).Single().Id == link);
      Check(store.RecordText("正文", "Editor", Now + 5).Note == note);
      Check(store.RecordImage(image, "Shots", Now + 6).Note == "发票 图片");
      Check(store.TogglePin(photo) && store.TogglePin(text) && store.MovePinned(text, photo, false));
      long[] expected = { text, photo, plain, link };
      Check(store.Count(query) == 4 && store.ReadOrder(query).SequenceEqual(expected) && store.CountPinned() == 2);
      var first = store.Find(query, 1);
      Check(first.Single().Note == note && store.Find(query, 1, first[0]).Single().Note == "发票 图片");
      Check(store.FindAt(query, 1, 2).Select(x => x.Id).SequenceEqual(expected.Skip(1).Take(2)));
      Check(store.ReadPage(expected, 0, 4, query.Text).Select(x => x!.Note).SequenceEqual(new[] { note, "发票 图片", "", "发票 网址" }));
      var hidden = new ClipQuery { HidePinned = true, Text = query.Text };
      Check(store.ReadOrder(hidden).SequenceEqual(expected.Skip(2)) && store.Count(hidden) == 2);
      Check(store.FindAt(hidden, 1, 1).Single().Id == link && store.Find(hidden, 1, store.Find(hidden, 1)[0]).Single().Id == link);
      Check(store.Count(new ClipQuery { Filter = ClipFilter.Pinned, HidePinned = true }) == 0);
      store.Backup(backup);
    }
    using (var store = new ClipStore(file))
      Check(store.Find(query).Select(x => x.Note).SequenceEqual(new[] { note, "发票 图片", "", "发票 网址" }));
    using (var destination = new ClipStore(Temp("notes-import.db")))
    {
      destination.Delete(new[] { destination.RecordText("旧", "", Now).Id });
      Check(destination.Import(backup, Temp("notes-empty-before.db"), Decode).Added == 4);
      Check(destination.Find(query).Select(x => x.Note).SequenceEqual(new[] { note, "发票 图片", "", "发票 网址" }));
      long text = destination.Find(query).First().Id;
      Check(text > 1 && destination.SetNote(text, "新备注"));
      Check(destination.SetNote(destination.Find(query).First().Id, ""));
      Check(destination.Import(backup, Temp("notes-nonempty-before.db"), Decode).Merged == 4);
      Check(destination.Get(text)!.Note == "新备注" && destination.Count(query) == 3);
    }
    Console.WriteLine("PASS searchable plain text, link and image notes, collapse, pagination, recopy, reopen and remapped imports");
  }

  static void NoteLifetime()
  {
    string file = Temp("notes-lifetime.db");
    long CountNotes()
    {
      using var connection = OpenFile(file);
      return connection.Number("SELECT count(*) FROM settings WHERE key GLOB 'note:*'");
    }

    using (var store = new ClipStore(file))
    {
      long id = store.RecordText("A", "", Now).Id;
      var plan = store.PlanClearUnpinned();
      Check(store.SetNote(id, "A的备注"));
      Reject<InvalidOperationException>(() => store.ClearUnpinned(plan));
      var deleted = store.Delete(new[] { id });
      Check(deleted[0].Note == "A的备注" && CountNotes() == 0 && !store.SetNote(id, "已删除"));
      Check(store.RestoreDeleted(deleted) == 1 && store.Get(id)!.Note == "A的备注");
      deleted = store.Delete(new[] { id });
      long second = store.RecordText("A", "", Now + 1).Id;
      Check(store.RestoreDeleted(deleted) == 0 && store.Get(second)!.Note == "A的备注");
      deleted = store.Delete(new[] { second });
      long third = store.RecordText("A", "", Now + 2).Id;
      Check(store.SetNote(third, "重填") && store.RestoreDeleted(deleted) == 0 && store.Get(third)!.Note == "重填");
      long pinned = store.RecordText("B", "", Now + 3).Id;
      Check(store.SetNote(pinned, "B的备注") && store.TogglePin(pinned));
      Check(CountNotes() == 2 && store.Expire(Now + 4) == 1 && CountNotes() == 1);
      Check(!store.TogglePin(pinned) && store.ClearUnpinned() == 1 && CountNotes() == 0);
      id = store.RecordText("C", "", Now + 4).Id;
      Check(store.SetNote(id, "C的备注") && CountNotes() == 1);
      // 模拟旧版无临时触发器，旧记录已被清除且同 ID 的正文不同。
      using (var old = OpenFile(file))
        Sql(old, "UPDATE clips SET content='D', digest=@hash WHERE id=@id",
          ("hash", ClipData.Digest(ClipData.Text("D", "", Now + 4))), ("id", id));
      Check(CountNotes() == 1 && store.Get(id)!.Note == "" && store.Count(new ClipQuery { Text = "C的备注" }) == 0);
    }
    using (var reopened = new ClipStore(file))
    {
      Check(CountNotes() == 0 && reopened.Find(new ClipQuery()).Single().Text == "D");
      Check(reopened.SetNote(reopened.Find(new ClipQuery()).Single().Id, "有效"));
      using (var raw = OpenFile(file)) Sql(raw, "UPDATE settings SET value=@value WHERE key GLOB 'note:*'", ("value", "\u202e"));
      string invalid = Temp("notes-invalid.db");
      Reject<InvalidDataException>(() => reopened.Backup(invalid));
      Check(!File.Exists(invalid));
    }
    Console.WriteLine("PASS note purge, undo, expiry, merged and stale IDs, malformed backup rejection");
  }
}
