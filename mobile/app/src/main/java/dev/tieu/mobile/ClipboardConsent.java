package dev.tieu.mobile;

import java.io.File;
import java.io.IOException;
import java.nio.file.Files;
import java.util.function.BiConsumer;

/** Serial DB worker only. Empty, private markers never contain clipboard data. */
final class ClipboardConsent {
  record Options(boolean automatic, boolean receiving) {}
  private static final int LEGACY = 1;
  private static final int GUARDED = 2;
  private final File read, write;

  ClipboardConsent(File directory) {
    if (directory == null) throw new IllegalStateException();
    read = new File(directory, "clipboard-read");
    write = new File(directory, "clipboard-write");
  }

  Options restore(int capture, int receive, BiConsumer<Integer, Integer> commit) {
    // Only old installations have 1. A missing marker for a guarded option
    // always means revoked, even if SQLite still says it was enabled.
    if (capture == LEGACY) {
      Options legacy = new Options(true, receive == LEGACY);
      save(legacy, commit);
      return legacy;
    }
    boolean enabled = capture == GUARDED && read.isFile();
    return new Options(enabled, enabled && receive == GUARDED && write.isFile());
  }

  void save(Options value, BiConsumer<Integer, Integer> commit) {
    boolean capture = value.automatic(), receive = capture && value.receiving();
    // Revoke first: unlinking a marker needs no new SQLite journal space.
    // If unlink fails, still attempt to revoke through the database.
    try {
      if (!capture) Files.deleteIfExists(read.toPath());
      if (!receive) Files.deleteIfExists(write.toPath());
    } catch (IOException | SecurityException failed) {
      // A stale marker may belong to another pairing. Never grant on error.
      commit.accept(0, 0);
      throw new IllegalStateException(failed);
    }
    commit.accept(capture ? GUARDED : 0, receive ? GUARDED : 0);
    try {
      if (capture) grant(read);
      if (receive) grant(write);
    } catch (IOException failed) {
      throw new IllegalStateException(failed);
    }
  }

  private static void grant(File marker) throws IOException {
    if (!marker.isFile()) Files.createFile(marker.toPath());
  }
}
