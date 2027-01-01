package dev.tieu.mobile;

import android.content.Context;
import android.database.Cursor;
import android.database.DatabaseUtils;
import android.database.sqlite.SQLiteDatabase;
import android.database.sqlite.SQLiteOpenHelper;
import android.os.SystemClock;
import java.io.IOException;
import java.security.GeneralSecurityException;
import java.util.ArrayList;
import java.util.List;

/** Accessed on one local executor. A pending item is a reference on its history row. */
final class SyncStore extends SQLiteOpenHelper {
  private final WeekRecorder week;
  private final ClipboardConsent consent;

  SyncStore(Context context, WeekRecorder week) {
    super(context, "tieu-history.db", null, 2);
    this.week = week;
    consent = new ClipboardConsent(context.getNoBackupFilesDir());
  }
  private boolean acceptsCodes;
  private boolean negotiated;
  private boolean revokeFailed;
  private ReconnectCopy.Local latest;
  private StartupCopy startup;

  @Override public void onConfigure(SQLiteDatabase db) {
    DatabaseUtils.longForQuery(db, "PRAGMA secure_delete=ON", null);
  }

  @Override public void onCreate(SQLiteDatabase db) {
    db.execSQL("CREATE TABLE clips(id INTEGER PRIMARY KEY AUTOINCREMENT, body TEXT NOT NULL UNIQUE,"
        + "created INTEGER NOT NULL, remote INTEGER NOT NULL, seq INTEGER UNIQUE, old INTEGER NOT NULL DEFAULT 0,"
        + "pending_code INTEGER NOT NULL DEFAULT 0)");
    db.execSQL("CREATE INDEX newest ON clips(created DESC,id DESC)");
    db.execSQL("CREATE TABLE link(id INTEGER PRIMARY KEY CHECK(id=1), peer BLOB, paired INTEGER NOT NULL DEFAULT 0,"
        + "sent INTEGER NOT NULL DEFAULT 0, cursor INTEGER NOT NULL DEFAULT 0,"
        + "capture INTEGER NOT NULL DEFAULT 0, receive INTEGER NOT NULL DEFAULT 0, codes INTEGER NOT NULL DEFAULT 0)");
    db.execSQL("INSERT INTO link(id) VALUES(1)");
  }

  @Override public void onUpgrade(SQLiteDatabase db, int oldVersion, int newVersion) {
    if (oldVersion != 1 || newVersion != 2) throw new IllegalStateException("Unsupported history version");
    db.execSQL("ALTER TABLE clips ADD COLUMN pending_code INTEGER NOT NULL DEFAULT 0");
    db.execSQL("ALTER TABLE link ADD COLUMN codes INTEGER NOT NULL DEFAULT 0");
  }

  record Info(boolean configured, boolean paired, int pending, boolean codes) {}

  Info info() {
    try (Cursor c = getReadableDatabase().rawQuery(
        "SELECT peer IS NOT NULL, paired,"
        + "(SELECT count(*) FROM clips WHERE seq IS NOT NULL OR pending_code=1), codes FROM link", null)) {
      if (!c.moveToFirst()) throw new IllegalStateException();
      return new Info(c.getInt(0) == 1, c.getInt(1) == 1, c.getInt(2), c.getInt(3) == 1 && c.getInt(1) == 1);
    }
  }

  ClipboardConsent.Options restoreOptions() {
    int capture, receive;
    try (Cursor c = getReadableDatabase().rawQuery("SELECT capture,receive FROM link WHERE paired=1", null)) {
      if (!c.moveToFirst()) return new ClipboardConsent.Options(false, false);
      capture = c.getInt(0);
      receive = c.getInt(1);
    }
    return consent.restore(capture, receive, this::commitOptions);
  }

  void options(ClipboardConsent.Options value) {
    consent.save(value, this::commitOptions);
  }

  private void commitOptions(int capture, int receive) {
    try (var update = getWritableDatabase().compileStatement("UPDATE link SET capture=?,receive=? WHERE paired=1")) {
      update.bindLong(1, capture);
      update.bindLong(2, receive);
      if (update.executeUpdateDelete() != 1) throw new IllegalStateException();
    }
  }

  Info shareCodes(boolean enabled) {
    revokeFailed = !enabled;
    SQLiteDatabase db = getWritableDatabase();
    Info saved;
    db.beginTransaction();
    try {
      db.execSQL("UPDATE link SET codes=? WHERE paired=1", new Object[]{enabled ? 1 : 0});
      if (!enabled) db.execSQL("UPDATE clips SET seq=NULL,pending_code=0 WHERE pending_code=1");
      saved = info();
      if (saved.codes() != enabled) throw new IllegalStateException();
      db.setTransactionSuccessful();
    } finally {
      db.endTransaction();
    }
    revokeFailed = false;
    return saved;
  }

  Peer peer() throws GeneralSecurityException, IOException {
    try (Cursor c = getReadableDatabase().rawQuery("SELECT peer,paired FROM link", null)) {
      if (!c.moveToFirst()) throw new GeneralSecurityException();
      Peer result = PeerVault.open(c.getBlob(0));
      if ((result.invitation == null) != (c.getInt(1) == 1)) throw new GeneralSecurityException();
      return result;
    }
  }

  void begin(Peer peer, boolean includeHistory) throws GeneralSecurityException, IOException {
    if (info().configured()) throw new IllegalStateException();
    // Save the invite and client-generated key together before any bytes go onto the wire.
    byte[] encoded = PeerVault.seal(peer, true);
    transact(db -> {
      db.execSQL("UPDATE link SET peer=? WHERE id=1", new Object[]{encoded});
      if (includeHistory) enqueueAll(db);
    });
  }

  void confirm(Peer confirmed) throws GeneralSecurityException, IOException {
    if (confirmed.invitation != null) throw new GeneralSecurityException();
    byte[] encoded = PeerVault.seal(confirmed, false);
    getWritableDatabase().execSQL("UPDATE link SET peer=?,paired=1 WHERE peer IS NOT NULL AND paired=0",
        new Object[]{encoded});
  }

  void forget() throws GeneralSecurityException, IOException {
    transact(db -> {
      db.execSQL("UPDATE clips SET seq=NULL,pending_code=0 WHERE seq IS NOT NULL OR pending_code=1");
      db.execSQL("DELETE FROM link");
      db.execSQL("INSERT INTO link(id) VALUES(1)");
    });
    revokeFailed = false;
    negotiated = acceptsCodes = false;
    PeerVault.erase();
  }

  List<Sync.Row> history(String query) {
    ArrayList<Sync.Row> rows = new ArrayList<>();
    String search = query == null ? "" : query.trim();
    try (Cursor c = getReadableDatabase().rawQuery(
        "SELECT id,created,remote,body FROM clips WHERE instr(lower(body),lower(?))>0"
        + " ORDER BY created DESC,id DESC LIMIT 500", new String[]{search})) {
      while (c.moveToNext()) rows.add(new Sync.Row(c.getLong(0), c.getLong(1), c.getInt(2) == 1, c.getString(3)));
    }
    return rows;
  }

  void delete(long id) {
    if (latest != null && latest.id() == id && startup != null) startup.cancel();
    getWritableDatabase().execSQL("DELETE FROM clips WHERE id=?", new Object[]{id});
  }

  void clear() {
    // Keep the cursor so deleting a history does not trigger a full re-import.
    getWritableDatabase().execSQL("DELETE FROM clips");
  }

  void includeHistory() {
    if (info().paired()) transact(this::enqueueAll);
  }

  private void enqueueAll(SQLiteDatabase db) {
    long sequence = scalar("SELECT sent FROM link");
    ArrayList<Long> ids = new ArrayList<>();
    try (Cursor c = db.rawQuery("SELECT id,body FROM clips ORDER BY created,id LIMIT 500", null)) {
      while (c.moveToNext()) if (TextPolicy.allow(c.getString(1))) ids.add(c.getLong(0));
    }
    db.execSQL("UPDATE clips SET seq=NULL WHERE seq IS NOT NULL AND pending_code=0");
    for (long id : ids) db.execSQL("UPDATE clips SET seq=?,old=1 WHERE id=?", new Object[]{++sequence, id});
    db.execSQL("UPDATE link SET sent=?", new Object[]{sequence});
  }

  // Return a retry watermark only for an ordinary automatic copy queued for a peer.
  long local(String text, long at, StartupCopy capture) {
    boolean fromReader = capture != null;
    if (startup != null) startup.cancel();
    startup = null;
    TextPolicy.Kind kind = TextPolicy.classify(text);
    boolean code = kind == TextPolicy.Kind.CODE;
    if (kind == TextPolicy.Kind.BLOCKED || (code && !info().codes())) return 0;
    long[] inserted = new long[1];
    transact(db -> {
      // Before the first handshake reserve the original queue order locally.
      // A legacy peer will park all code references before any payload is sent.
      boolean assign = !code || !negotiated || acceptsCodes;
      if (assign) db.execSQL("UPDATE link SET sent=sent+1 WHERE peer IS NOT NULL");
      db.execSQL("INSERT OR REPLACE INTO clips(body,created,remote,seq,old,pending_code)"
          + " VALUES(?,?,0,(SELECT sent FROM link WHERE peer IS NOT NULL AND ?=1),0,?)",
          new Object[]{text, at, assign ? 1 : 0, code ? 1 : 0});
      if (fromReader) inserted[0] = DatabaseUtils.longForQuery(db, "SELECT last_insert_rowid()", null);
      trim(db, true);
    });
    // Sending an old clip by hand must not refresh its age or let an older
    // automatic candidate resurface when the connection returns.
    latest = fromReader ? new ReconnectCopy.Local(inserted[0], at,
        System.currentTimeMillis(), SystemClock.elapsedRealtime()) : null;
    startup = capture;
    if (fromReader) week.count(WeekStats.Counter.CAPTURED, 1);
    return fromReader && !code ? scalar("SELECT CASE WHEN peer IS NULL THEN 0 ELSE sent END FROM link") : 0;
  }

  record Request(long cursor, List<Wire.Item> outgoing) {}

  // Older peers acknowledge even rejected rows. Park only the pending code
  // references outside the sequence until a compatible connection is made.
  long connected(Wire wire, ReconnectCopy session) {
    boolean supported = wire.supportsCodes();
    negotiated = true;
    acceptsCodes = supported;
    if (info().codes()) transact(db -> {
      if (!supported) {
        db.execSQL("UPDATE clips SET seq=NULL WHERE pending_code=1");
        return;
      }
      long sequence = scalar("SELECT sent FROM link");
      ArrayList<Long> waiting = new ArrayList<>();
      try (Cursor c = db.rawQuery("SELECT id FROM clips WHERE pending_code=1 AND seq IS NULL ORDER BY created,id", null)) {
        while (c.moveToNext()) waiting.add(c.getLong(0));
      }
      for (long id : waiting)
        db.execSQL("UPDATE clips SET seq=? WHERE id=?", new Object[]{++sequence, id});
      if (!waiting.isEmpty()) db.execSQL("UPDATE link SET sent=?", new Object[]{sequence});
    });
    session.connected(wire.supportsReconnect(), latest, wire.connectedAt(),
        System.currentTimeMillis(), SystemClock.elapsedRealtime());
    return scalar("SELECT sent FROM link");
  }

  // Probe only if this reader still owns the ordinary, unsent queue tail.
  // Recheck in prepare() since another copy may arrive during negotiation.
  boolean startupQueued(long watermark) {
    return startup != null && startup.canProbe() && latest != null && watermark > 0
        && DatabaseUtils.longForQuery(getReadableDatabase(),
            "SELECT count(*) FROM clips WHERE id=? AND seq=? AND old=0 AND remote=0 AND pending_code=0",
            new String[]{Long.toString(latest.id()), Long.toString(watermark)}) == 1;
  }

  Request prepare(long watermark, ReconnectCopy session, long startupGreeting) {
    if (revokeFailed) throw new IllegalStateException();
    ArrayList<Wire.Item> outgoing = new ArrayList<>();
    ArrayList<Long> skipped = null;
    try (Cursor c = getReadableDatabase().rawQuery(
        "SELECT seq,created,body,old,pending_code,id,remote FROM clips WHERE seq IS NOT NULL ORDER BY seq", null)) {
      while (outgoing.size() < Wire.BATCH && c.moveToNext()) {
        String body = c.getString(2);
        long seq = c.getLong(0);
        boolean code = c.getInt(4) == 1;
        TextPolicy.Kind kind = TextPolicy.classify(body);
        if (code ? acceptsCodes && kind == TextPolicy.Kind.CODE && info().codes() : kind == TextPolicy.Kind.TEXT) {
          long copied = c.getLong(1);
          boolean historical = c.getInt(3) != 0;
          boolean queued = seq <= watermark;
          boolean remote = c.getInt(6) != 0;
          long wall = System.currentTimeMillis(), elapsed = SystemClock.elapsedRealtime();
          boolean boot = startupGreeting > 0 && startup != null && startup.eligible(latest, c.getLong(5),
              copied, seq, watermark, startupGreeting, historical, remote, code, wall, elapsed);
          boolean resume = !boot && startup != null && startup.current()
              && session.eligible(latest, c.getLong(5), copied, queued, historical,
              remote, wall, elapsed);
          outgoing.add(new Wire.Item(seq, copied, body, !boot && !resume && (historical || queued),
              code, resume, boot ? startup : null));
        } else {
          // A stricter policy after upgrade must not block later items or silently
          // re-enable a previously rejected pending copy when the policy is relaxed.
          if (skipped == null) skipped = new ArrayList<>();
          skipped.add(seq);
        }
      }
    }
    if (skipped != null) {
      for (long seq : skipped)
        getWritableDatabase().execSQL("UPDATE clips SET seq=NULL,pending_code=0 WHERE seq=?", new Object[]{seq});
    }
    return new Request(scalar("SELECT cursor FROM link"), outgoing);
  }

  // Resolve the two cursors in one transaction. Filtered rows still advance the remote
  // watermark, so retrying a sensitive or duplicate item can never block later items.
  Wire.Item merge(Request request, Wire.Batch batch) {
    long now = System.currentTimeMillis();
    long tail = scalar("SELECT sent FROM link");
    if (batch.after < 0 || batch.after > tail || batch.items.size() > 8)
      throw new IllegalStateException();
    if (request.outgoing().isEmpty() && batch.items.isEmpty()) return null;
    SQLiteDatabase db = getWritableDatabase();
    Wire.Item live = null;
    int received = 0;
    db.beginTransaction();
    try {
      if (batch.after > 0) db.execSQL("UPDATE clips SET seq=NULL,pending_code=0 WHERE seq<=?", new Object[]{batch.after});
      long cursor = request.cursor();
      long previous = 0;
      for (Wire.Item item : batch.items) {
        if (item.sequence <= previous) throw new IllegalStateException();
        previous = item.sequence;
        if (item.sequence <= cursor) continue;
        cursor = item.sequence;
        if (item.createdAt <= 0 || item.createdAt > now + 300000 || !TextPolicy.allow(item.text)) continue;
        // Equal time must not replace a pending local event, including its queue sequence.
        if (DatabaseUtils.longForQuery(db, "SELECT count(*) FROM clips WHERE body=? AND created>=?",
            new String[]{item.text, Long.toString(item.createdAt)}) != 0) continue;
        db.execSQL("INSERT OR REPLACE INTO clips(body,created,remote) VALUES(?,?,1)",
            new Object[]{item.text, item.createdAt});
        received++;
        if (Freshness.recent(item.createdAt, now)) live = Freshness.newer(live, item);
      }
      if (cursor != request.cursor()) {
        db.execSQL("UPDATE link SET cursor=?", new Object[]{cursor});
        trim(db, false);
      }
      db.setTransactionSuccessful();
    } finally {
      db.endTransaction();
    }
    // This exact queue was acknowledged. Do not inspect its final row on
    // later idle reconnects or retain the reader binding after delivery.
    if (batch.after == tail && startup != null) {
      startup.cancel();
      startup = null;
    }
    week.count(WeekStats.Counter.RECEIVED, received);
    return live;
  }

  // Keep a row reference across sleep, never a second clipboard history.
  // The AUTOINCREMENT id changes on replacement even for identical text.
  long remoteId(String body, long created) {
    return DatabaseUtils.longForQuery(getReadableDatabase(),
        "SELECT coalesce(max(id),0) FROM clips WHERE body=? AND created=? AND remote=1",
        new String[]{body, Long.toString(created)});
  }

  String remoteText(long id, long created) {
    try (Cursor row = getReadableDatabase().rawQuery(
        "SELECT body FROM clips WHERE id=? AND created=? AND remote=1",
        new String[]{Long.toString(id), Long.toString(created)})) {
      return row.moveToFirst() ? row.getString(0) : null;
    }
  }

  private long scalar(String sql) {
    return DatabaseUtils.longForQuery(getReadableDatabase(), sql, null);
  }

  private static void trim(SQLiteDatabase db, boolean localInsert) {
    // A peer's wall clock can be ahead. Never evict an unsent copy just because
    // received rows sort ahead of it. When the queue itself fills, drop its oldest
    // sequence. Also keep a new offline local insertion when no peer is configured.
    db.execSQL("DELETE FROM clips WHERE id IN (SELECT id FROM clips ORDER BY "
        + "(?=1 AND id=last_insert_rowid()) DESC,(seq IS NOT NULL OR pending_code=1) DESC,created DESC,id DESC LIMIT -1 OFFSET 500)",
        new Object[]{localInsert ? 1 : 0});
  }

  private void transact(java.util.function.Consumer<SQLiteDatabase> update) {
    SQLiteDatabase db = getWritableDatabase();
    db.beginTransaction();
    try {
      update.accept(db);
      db.setTransactionSuccessful();
    } finally {
      db.endTransaction();
    }
  }
}
