package dev.tieu.mobile;
interface IClipEvents {
  oneway void ready(boolean success);
  oneway void captured(String text, long copied);
  boolean mayWrite(long token);
  oneway void requestRead(long ticket);
  oneway void writeResult(long token, boolean attempted, boolean confirmed);
  // Fixed reasons only. Do not return clipboard values or platform error messages.
  const int UNAVAILABLE = 0;
  const int EXPIRED = 1;
  const int PROTECTED_CLIP = 2;
  const int NEWER_CLIP = 3;
  const int LOCKED = 4;
  oneway void writeSkipped(long token, int reason);
  // No clipboard data is disclosed for a filtered or locked change.
  oneway void readSkipped(boolean duplicate);
}
