package dev.tieu.mobile;

import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.KeyStore;
import java.util.Arrays;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

/** Only encrypted pairing data goes into SQLite. No plain-text fallback. */
final class PeerVault {
  private static final String ALIAS = "dev.tieu.mobile.pair.v1";
  private static final String PROVIDER = "AndroidKeyStore";
  private static final int IV_LENGTH = 12;

  private static KeyStore keys() throws IOException, GeneralSecurityException {
    KeyStore keys = KeyStore.getInstance(PROVIDER);
    keys.load(null);
    return keys;
  }

  static void erase() throws IOException, GeneralSecurityException {
    KeyStore keys = keys();
    if (keys.containsAlias(ALIAS)) keys.deleteEntry(ALIAS);
  }

  static byte[] seal(Peer peer, boolean newPair) throws IOException, GeneralSecurityException {
    SecretKey key;
    if (newPair) {
      erase();
      KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, PROVIDER);
      generator.init(new KeyGenParameterSpec.Builder(ALIAS,
          KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
          .setKeySize(256).setBlockModes(KeyProperties.BLOCK_MODE_GCM)
          .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build());
      key = generator.generateKey();
    } else {
      key = (SecretKey) keys().getKey(ALIAS, null);
    }
    Cipher box = Cipher.getInstance("AES/GCM/NoPadding");
    box.init(Cipher.ENCRYPT_MODE, key);
    byte[] iv = box.getIV();
    if (iv.length != IV_LENGTH) throw new GeneralSecurityException();
    byte[] clear = peer.save().getBytes(StandardCharsets.US_ASCII);
    try {
      byte[] data = box.doFinal(clear);
      byte[] output = Arrays.copyOf(iv, iv.length + data.length);
      System.arraycopy(data, 0, output, iv.length, data.length);
      return output;
    } finally {
      Arrays.fill(clear, (byte) 0);
    }
  }

  static Peer open(byte[] input) throws IOException, GeneralSecurityException {
    if (input == null || input.length <= IV_LENGTH + 16 || input.length > 256)
      throw new GeneralSecurityException();
    Cipher box = Cipher.getInstance("AES/GCM/NoPadding");
    box.init(Cipher.DECRYPT_MODE, keys().getKey(ALIAS, null),
        new GCMParameterSpec(128, input, 0, IV_LENGTH));
    byte[] clear = box.doFinal(input, IV_LENGTH, input.length - IV_LENGTH);
    try {
      return Peer.restore(new String(clear, StandardCharsets.US_ASCII));
    } finally {
      Arrays.fill(clear, (byte) 0);
    }
  }
}
