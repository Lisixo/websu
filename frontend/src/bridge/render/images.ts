function resolveImageMime(mimeId: number): string {
  switch (mimeId) {
    case 1:
      return 'image/png';
    case 2:
      return 'image/jpeg';
    case 3:
      return 'image/webp';
    default:
      return '';
  }
}

async function decodeEncodedImageBitmap(
  encodedCopy: Uint8Array<ArrayBuffer>,
  mimeId: number,
): Promise<ImageBitmap> {
  if (typeof createImageBitmap !== 'function') {
    throw new Error('createImageBitmap is unavailable in this browser');
  }

  const mime = resolveImageMime(mimeId);
  const blob = new Blob([encodedCopy], mime ? { type: mime } : undefined);

  try {
    return await createImageBitmap(blob, {
      premultiplyAlpha: 'none',
      colorSpaceConversion: 'none',
      imageOrientation: 'none',
    });
  } catch {
    return await createImageBitmap(blob);
  }
}

export function decodeAndUploadImage(
  encodedSlice: Uint8Array,
  mimeId: number,
  onDecoded: (bitmap: ImageBitmap) => void,
  backendTag: string,
  texId: number,
): void {
  // Synchronously copy out of the shared command scratch buffer before async decoding.
  const copy = new Uint8Array(encodedSlice.byteLength);
  copy.set(encodedSlice);

  void decodeEncodedImageBitmap(copy, mimeId)
    .then((bitmap) => {
      try {
        onDecoded(bitmap);
      } finally {
        bitmap.close();
      }
    })
    .catch((err) => {
      console.warn(`[${backendTag} uploadEncodedTexture] decode failed for tex ${texId}:`, err);
    });
}
