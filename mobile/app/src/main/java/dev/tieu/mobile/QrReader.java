package dev.tieu.mobile;

import com.google.zxing.BinaryBitmap;
import com.google.zxing.PlanarYUVLuminanceSource;
import com.google.zxing.ReaderException;
import com.google.zxing.common.HybridBinarizer;
import com.google.zxing.qrcode.QRCodeReader;
import java.io.IOException;
import java.nio.ByteBuffer;

/** Only considers the square that is visible in the camera preview. */
final class QrReader {
  private final QRCodeReader decoder = new QRCodeReader();
  private byte[] pixels;

  String read(ByteBuffer luma, int width, int height, int stride) {
    int side = Math.min(width, height);
    if (side < 96 || side > 1280 || width > stride || stride > 8192
        || (long) (height - 1) * stride + width > luma.remaining()) return null;
    if (pixels == null || pixels.length != side * side) pixels = new byte[side * side];
    int start = luma.position() + (height - side) / 2 * stride + (width - side) / 2;
    for (int i = 0; i < side; i++) {
      luma.position(start + i * stride);
      luma.get(pixels, i * side, side);
    }
    var source = new PlanarYUVLuminanceSource(pixels, side, side, 0, 0, side, side, false);
    try {
      String code = decoder.decode(new BinaryBitmap(new HybridBinarizer(source))).getText();
      Peer.parse(code);
      return code;
    } catch (ReaderException | IOException ignored) {
      return null;
    } finally {
      decoder.reset();
    }
  }
}
