import { request } from '@umijs/max';

// ─── TTS/ASR Voice Provider API ──────────────────────────────────

export interface VoiceProviderDto {
  providerId: string;
  name: string;
  endpoint: string;
  hasApiKey: boolean;
  description?: string;
  isEnabled: boolean;
  ttsModelCount: number;
  asrModelCount: number;
  createdAt: string;
  updatedAt: string;
}

export interface VoiceProviderDetailDto {
  providerId: string;
  name: string;
  endpoint: string;
  hasApiKey: boolean;
  description?: string;
  isEnabled: boolean;
  ttsModels: TtsModelDto[];
  asrModels: AsrModelDto[];
  createdAt: string;
  updatedAt: string;
}

export interface UpsertVoiceProviderRequest {
  providerId: string;
  name: string;
  endpoint: string;
  apiKey?: string;
  description?: string;
  isEnabled: boolean;
}

export interface TtsModelDto {
  modelId: string;
  name: string;
  path?: string;
  voices: string[];
  audioFormats: string[];
  sampleRates: number[];
  supportsStreaming: boolean;
  supportsInstructions: boolean;
  supportsVoiceCloning: boolean;
  supportsVoiceDesign: boolean;
  isDeprecated: boolean;
  isDefault: boolean;
  sortOrder: number;
}

export interface UpsertTtsModelRequest {
  modelId: string;
  name: string;
  path?: string;
  voices?: string[];
  audioFormats?: string[];
  sampleRates?: number[];
  supportsStreaming: boolean;
  supportsInstructions: boolean;
  supportsVoiceCloning: boolean;
  supportsVoiceDesign: boolean;
  isDeprecated: boolean;
  isDefault: boolean;
  sortOrder: number;
}

export interface AsrModelDto {
  modelId: string;
  name: string;
  path?: string;
  languages: string[];
  sampleRates: number[];
  supportsEmotion: boolean;
  supportsTimestamps: boolean;
  supportsHotWords: boolean;
  isDeprecated: boolean;
  isDefault: boolean;
  sortOrder: number;
}

export interface UpsertAsrModelRequest {
  modelId: string;
  name: string;
  path?: string;
  languages?: string[];
  sampleRates?: number[];
  supportsEmotion: boolean;
  supportsTimestamps: boolean;
  supportsHotWords: boolean;
  isDeprecated: boolean;
  isDefault: boolean;
  sortOrder: number;
}

export async function listVoiceProviders(): Promise<VoiceProviderDto[]> {
  return request('/api/voice-providers', { method: 'GET' });
}

export async function getVoiceProvider(providerId: string): Promise<VoiceProviderDetailDto> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}`, { method: 'GET' });
}

export async function createVoiceProvider(req: UpsertVoiceProviderRequest): Promise<VoiceProviderDto> {
  return request('/api/voice-providers', { method: 'POST', data: req });
}

export async function updateVoiceProvider(
  providerId: string, req: UpsertVoiceProviderRequest,
): Promise<VoiceProviderDto> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}`, {
    method: 'PUT', data: req,
  });
}

export async function deleteVoiceProvider(providerId: string): Promise<void> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}`, { method: 'DELETE' });
}

// ─── TTS Model API ───────────────────────────────────────────────

export async function listTtsModels(providerId: string): Promise<TtsModelDto[]> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}/tts-models`, {
    method: 'GET',
  });
}

export async function createTtsModel(
  providerId: string, req: UpsertTtsModelRequest,
): Promise<TtsModelDto> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}/tts-models`, {
    method: 'POST', data: req,
  });
}

export async function updateTtsModel(
  providerId: string, modelId: string, req: UpsertTtsModelRequest,
): Promise<TtsModelDto> {
  return request(
    `/api/voice-providers/${encodeURIComponent(providerId)}/tts-models/${encodeURIComponent(modelId)}`,
    { method: 'PUT', data: req },
  );
}

export async function deleteTtsModel(providerId: string, modelId: string): Promise<void> {
  return request(
    `/api/voice-providers/${encodeURIComponent(providerId)}/tts-models/${encodeURIComponent(modelId)}`,
    { method: 'DELETE' },
  );
}

// ─── ASR Model API ───────────────────────────────────────────────

export async function listAsrModels(providerId: string): Promise<AsrModelDto[]> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}/asr-models`, {
    method: 'GET',
  });
}

export async function createAsrModel(
  providerId: string, req: UpsertAsrModelRequest,
): Promise<AsrModelDto> {
  return request(`/api/voice-providers/${encodeURIComponent(providerId)}/asr-models`, {
    method: 'POST', data: req,
  });
}

export async function updateAsrModel(
  providerId: string, modelId: string, req: UpsertAsrModelRequest,
): Promise<AsrModelDto> {
  return request(
    `/api/voice-providers/${encodeURIComponent(providerId)}/asr-models/${encodeURIComponent(modelId)}`,
    { method: 'PUT', data: req },
  );
}

export async function deleteAsrModel(providerId: string, modelId: string): Promise<void> {
  return request(
    `/api/voice-providers/${encodeURIComponent(providerId)}/asr-models/${encodeURIComponent(modelId)}`,
    { method: 'DELETE' },
  );
}

// ─── TTS Voice Synthesis API ─────────────────────────────────────

export async function synthesizeTts(params: {
  text: string;
  voice?: string;
  format?: string;
}, signal?: AbortSignal): Promise<Blob> {
  return (await requestVoice('/api/voice/tts/synthesize', JSON.stringify(params), signal)).blob();
}

// ─── ASR Voice Recognition API ────────────────────────────────────

export async function requestAsrTicket(signal?: AbortSignal): Promise<{ ticket: string }> {
  return (await requestVoice('/api/voice/asr/ticket', '{}', signal)).json();
}

export async function recognizeAsr(audioBlob: Blob, signal?: AbortSignal): Promise<{ text: string; emotion?: string }> {
  const form = new FormData();
  form.append('audio', audioBlob, 'recording.wav');
  return (await requestVoice('/api/voice/asr/recognize', form, signal)).json();
}

async function requestVoice(url: string, body: string | FormData, signal?: AbortSignal): Promise<Response> {
  const token = localStorage.getItem('pudding_token');
  const response = await fetch(url, { method: 'POST', body, signal,
    headers: { ...(typeof body === 'string' ? { 'Content-Type': 'application/json' } : {}), ...(token ? { Authorization: `Bearer ${token}` } : {}) },
  });
  if (!response.ok) {
    const failure = await response.json().catch(() => ({}));
    throw new Error(failure.message || failure.Message || '语音服务请求失败，请检查语音设置。');
  }
  return response;
}

export async function* streamSpeech(text: string, signal: AbortSignal): AsyncGenerator<{ data: string; sampleRate: number }> {
  const token = localStorage.getItem('pudding_token');
  const response = await fetch('/api/voice/tts/stream', {
    method: 'POST', signal,
    headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: `Bearer ${token}` } : {}) },
    body: JSON.stringify({ text }),
  });
  if (!response.ok || !response.body) {
    const error = await response.json().catch(() => ({}));
    throw new Error(error.message || '语音服务无法连接，请检查语音设置。');
  }
  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let buffer = '';
  try {
    for (;;) {
      const { done, value } = await reader.read();
      if (done) throw new Error('语音连接提前中断，请重试。');
      buffer += decoder.decode(value, { stream: true });
      let end: number;
      while ((end = buffer.indexOf('\n\n')) >= 0) {
        const block = buffer.slice(0, end); buffer = buffer.slice(end + 2);
        const payload = block.split('\n').filter((line) => line.startsWith('data:')).map((line) => line.slice(5).trim()).join('\n');
        if (!payload) continue;
        const event = JSON.parse(payload);
        if (event.type === 'failed') throw new Error(event.message || '语音生成失败。');
        if (event.type === 'completed') return;
        if (event.type === 'audio') yield { data: event.data, sampleRate: event.sampleRate };
      }
      if (buffer.length > 2 * 1024 * 1024) throw new Error('语音响应过大，请重试。');
    }
  } finally { await reader.cancel().catch(() => {}); reader.releaseLock(); }
}
