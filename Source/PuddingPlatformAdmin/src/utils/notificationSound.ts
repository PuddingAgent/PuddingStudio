export type SoundScene = 'completion' | 'attention';
export type SoundPreset = 'wood' | 'bell';

export interface SceneSound {
  enabled: boolean;
  preset: SoundPreset;
}

export const DEFAULT_SOUNDS: Record<SoundScene, SceneSound> = {
  completion: { enabled: true, preset: 'wood' },
  attention: { enabled: true, preset: 'bell' },
};

// Seconds on the audio clock. The last note rings out a little longer.
const melodies = {
  completion: [
    { hz: 523.25, at: 0, duration: 0.58, weight: 0.86 },
    { hz: 783.99, at: 0.19, duration: 0.76, weight: 0.78 },
  ],
  attention: [
    { hz: 659.25, at: 0, duration: 0.42, weight: 0.95 },
    { hz: 880, at: 0.16, duration: 0.42, weight: 0.8 },
    { hz: 739.99, at: 0.36, duration: 0.74, weight: 1 },
  ],
};

const timbres = {
  wood: { attack: 0.022, overtone: 2, strength: 0.12 },
  bell: { attack: 0.012, overtone: 2.76, strength: 0.16 },
};

let context: AudioContext | undefined;

function getContext() {
  if (typeof window === 'undefined') return;
  if (!context || context.state === 'closed') {
    const AudioCtx =
      window.AudioContext ||
      (window as Window & { webkitAudioContext?: typeof AudioContext })
        .webkitAudioContext;
    if (AudioCtx) context = new AudioCtx();
  }
  return context;
}

async function unlockAudio() {
  try {
    const ctx = getContext();
    if (ctx && ctx.state !== 'running') await ctx.resume();
    return ctx?.state === 'running';
  } catch {
    // A later gesture may succeed after an autoplay denial or interruption.
    return false;
  }
}

if (typeof window !== 'undefined') {
  const unlock = () => {
    if (context?.state !== 'running') void unlockAudio();
  };
  window.addEventListener('click', unlock, true);
  window.addEventListener('keydown', unlock, true);
}

/** Never queue old alerts on a suspended audio clock. */
export function playNotificationSound(
  scene: SoundScene,
  preset: SoundPreset,
  volume: number,
): boolean {
  if (!Number.isFinite(volume) || volume <= 0) return false;
  try {
    const ctx = getContext();
    if (!ctx || ctx.state !== 'running') return false;
    const start = ctx.currentTime;
    const { attack, overtone, strength } = timbres[preset];
    for (const { hz, at, duration, weight } of melodies[scene]) {
      const t = start + at;
      const peak = Math.min(1, volume) * 0.25 * weight;
      for (const [frequency, amplitude, length] of [
        [hz, peak, duration],
        [hz * overtone, peak * strength, duration * 0.48],
      ]) {
        const osc = ctx.createOscillator();
        const envelope = ctx.createGain();
        osc.type = 'sine';
        osc.frequency.setValueAtTime(frequency, t);
        envelope.gain.setValueAtTime(0, t);
        envelope.gain.linearRampToValueAtTime(amplitude, t + attack);
        envelope.gain.exponentialRampToValueAtTime(0.00001, t + length);
        osc.connect(envelope);
        envelope.connect(ctx.destination);
        osc.start(t);
        osc.stop(t + length);
      }
    }
    return true;
  } catch {
    return false;
  }
}

/** Manual playback bypasses the notification policy and never starts cooldown. */
export async function previewNotificationSound(
  scene: SoundScene,
  preset: SoundPreset,
  volume: number,
) {
  return (await unlockAudio()) && playNotificationSound(scene, preset, volume);
}
