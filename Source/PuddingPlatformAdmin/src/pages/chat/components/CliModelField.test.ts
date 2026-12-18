import { formatCliModelOptions, isRecommendedCliModel, sortCliModelEntries } from './CliModelField';

const all19Models: Record<string, string> = {
  'gemini-4-neon-high': 'Gemini 4 Neon (High)',
  'gemini-4-neon-xhigh': 'Gemini 4 Neon (XHigh)',
  'gemini-4-neon-medium': 'Gemini 4 Neon (Medium)',
  'gemini-4-neon-low': 'Gemini 4 Neon (Low)',
  'gemini-4-carbon-medium': 'Gemini 4 Carbon (Medium)',
  'gemini-4-carbon-high': 'Gemini 4 Carbon (High)',
  'gemini-4-carbon-low': 'Gemini 4 Carbon (Low)',
  'gemini-4-hydrogen-high': 'Gemini 4 Hydrogen (High)',
  'gemini-4-hydrogen-xhigh': 'Gemini 4 Hydrogen (XHigh)',
  'gemini-4-hydrogen-medium': 'Gemini 4 Hydrogen (Medium)',
  'gemini-4-hydrogen-low': 'Gemini 4 Hydrogen (Low)',
  'gemini-pro-orchestrator-neon': 'Orchestrator (Neon)',
  'gemini-pro-orchestrator': 'Orchestrator (Carbon)',
  'claude-opus-5-5-low': 'Claude Opus 5.5 (Low)',
  'claude-opus-5-5-medium': 'Claude Opus 5.5 (Medium)',
  'claude-opus-5-5-high': 'Claude Opus 5.5 (High)',
  'claude-sonnet-5-5-low': 'Claude Sonnet 5.5 (Low)',
  'claude-sonnet-5-5-medium': 'Claude Sonnet 5.5 (Medium)',
  'claude-sonnet-5-5-high': 'Claude Sonnet 5.5 (High)',
};

test('19 个反重力模型完整保留，Sonnet 5.5 推荐排最前，Opus 5.5 保留在末尾', () => {
  const options = formatCliModelOptions(all19Models, '', '反重力', '');
  expect(options).toHaveLength(20);
  expect(options[0]).toEqual({ value: '', label: '跟随反重力默认模型' });
  expect(options.slice(1, 4)).toEqual([
    { value: 'claude-sonnet-5-5-high', label: 'Claude Sonnet 5.5 (High) · 推荐' },
    { value: 'claude-sonnet-5-5-medium', label: 'Claude Sonnet 5.5 (Medium) · 推荐' },
    { value: 'claude-sonnet-5-5-low', label: 'Claude Sonnet 5.5 (Low) · 推荐' },
  ]);
  expect(options.slice(-3).map((o) => o.value)).toEqual([
    'claude-opus-5-5-low',
    'claude-opus-5-5-medium',
    'claude-opus-5-5-high',
  ]);
  expect(isRecommendedCliModel('claude-sonnet-5-5-high')).toBe(true);
  expect(isRecommendedCliModel('claude-opus-5-5-high')).toBe(false);
  expect(sortCliModelEntries(Object.entries(all19Models)).map(([id]) => id)[0]).toBe('claude-sonnet-5-5-high');
});
