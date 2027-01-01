package dev.tieu.mobile;
import dev.tieu.mobile.IClipEvents;
interface IClipAccess {
  oneway void begin(IClipEvents client) = 1;
  oneway void apply(String text, long copied, long expires, boolean codes, long heldSince, long token) = 2;
  oneway void allowRead(long ticket, boolean codes) = 3;
  oneway void end() = 4;
  void destroy() = 16777114;
}
