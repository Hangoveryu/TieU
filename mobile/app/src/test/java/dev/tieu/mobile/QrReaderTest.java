package dev.tieu.mobile;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;
import com.google.zxing.BarcodeFormat;
import com.google.zxing.qrcode.QRCodeWriter;
import java.nio.ByteBuffer;
import org.junit.Test;

public class QrReaderTest {
  private static final String SAMPLE = "tieu://pair/1/192.168.1.10/39768/"
      + "A".repeat(43) + "/" + "A".repeat(43);

  private ByteBuffer frame(String value) throws Exception {
    var qr = new QRCodeWriter().encode(value, BarcodeFormat.QR_CODE, 400, 400);
    // Simulate a rotated sensor with a padded 640×400 Y plane.
    var data = ByteBuffer.allocate(672 * 400);
    for (int y = 0; y < 400; y++) {
      for (int x = 0; x < 400; x++) {
        data.put(y * 672 + 120 + x, (byte) (qr.get(y, 399 - x) ? 0 : 255));
      }
    }
    return data;
  }

  @Test public void readsInvitationFromPaddedFrame() throws Exception {
    assertEquals(SAMPLE, new QrReader().read(frame(SAMPLE), 640, 400, 672));
  }

  @Test public void ignoresOtherQrAndMalformedFrames() throws Exception {
    var reader = new QrReader();
    assertNull(reader.read(frame("https://example.invalid/"), 640, 400, 672));
    assertNull(reader.read(frame(SAMPLE.replace("192.168.", "203.0.")), 640, 400, 672));
    assertNull(reader.read(ByteBuffer.allocate(256), 640, 400, 672));
    assertNull(reader.read(ByteBuffer.allocate(640 * 400), 640, 400, 399));
  }
}
