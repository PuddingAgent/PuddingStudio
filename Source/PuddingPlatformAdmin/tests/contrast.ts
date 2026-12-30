// Supported inputs are opaque semantic tokens and Chromium's computed rgb() values.
function luminance(color: string) {
  const channels = /^#[a-f0-9]{6}$/i.test(color)
    ? [1, 3, 5].map((start) => parseInt(color.slice(start, start + 2), 16))
    : /^rgb\((\d+), (\d+), (\d+)\)$/.exec(color)?.slice(1).map(Number);
  if (!channels) throw new Error('Expected an opaque sRGB color: ' + color);
  const [r, g, b] = channels.map((value) => {
    const c = value / 255;
    return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

export function contrast(fg: string, bg: string) {
  const a = luminance(fg);
  const b = luminance(bg);
  return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
}
