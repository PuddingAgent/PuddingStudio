// 敏感信息护栏：默认阻止 .env / 私钥 / 数据目录密钥配置进入对话，
// 其余文本在入草稿时统一脱敏（API Key / Token / 口令 / 连接串）。

const SAFE_ENV_SUFFIX = /\.(example|sample|template|dist)$/i;
const PRIVATE_KEY_NAMES = /^(id_rsa|id_dsa|id_ecdsa|id_ed25519)(\.pub)?$/i;
const SECRET_EXTENSIONS = /\.(pem|key|pfx|p12|ppk|jks|keystore|kdbx)$/i;

export interface BlockedReason {
  code: 'env' | 'private-key' | 'data-secret';
  message: string;
}

/** 返回阻止原因；undefined 表示允许直接引用。 */
export function blockedReason(path: string): BlockedReason | undefined {
  const normalized = path.replace(/\\/g, '/');
  const name = normalized.split('/').filter(Boolean).pop() ?? '';
  if (/^\.env(\..+)?$/i.test(name) && !SAFE_ENV_SUFFIX.test(name))
    return {
      code: 'env',
      message: '环境变量文件通常含密钥，默认不允许加入对话',
    };
  if (PRIVATE_KEY_NAMES.test(name) || SECRET_EXTENSIONS.test(name))
    return {
      code: 'private-key',
      message: '私钥或证书文件默认不允许加入对话',
    };
  if (
    /(^|\/)llm\.providers\.json$/i.test(normalized) ||
    /^[a-z]:\/data\/(config|secrets)(\/|$)/i.test(normalized) ||
    /(^|\/)(secrets?|credentials?)(\.[a-z]+)?$/i.test(normalized)
  )
    return {
      code: 'data-secret',
      message: '数据目录中的密钥配置默认不允许加入对话',
    };
  return undefined;
}

export interface RedactionResult {
  text: string;
  count: number;
  kinds: string[];
}

const MASK = '[已脱敏]';
const PLACEHOLDER_VALUES =
  /^(string|number|boolean|null|undefined|true|false|none|\*+|x+|\.{3}|\[已脱敏\]|<[^>]*>|\$\{[^}]*\}|\{\{[^}]*\}\}|process\.env.*|your[-_ ].*|changeme)$/i;

const KEY_NAME =
  '(?:api[ _-]?key|secret(?:[_-]?key)?|client[_-]?secret|access[_-]?key|private[_-]?key|auth[_-]?token|access[_-]?token|refresh[_-]?token|token|passwd|password|pwd|passphrase|authorization|control[_-]?token)';

export function redactSecrets(input: string): RedactionResult {
  let count = 0;
  const kinds = new Set<string>();
  const hit = (kind: string) => {
    count++;
    kinds.add(kind);
    return MASK;
  };
  let text = input;

  text = text.replace(
    /-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z ]*PRIVATE KEY-----|$)/g,
    () => hit('私钥'),
  );
  // 常见厂商令牌格式
  text = text.replace(
    /\b(?:sk-[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9-]{10,}|AIza[0-9A-Za-z_-]{30,})\b/g,
    () => hit('令牌'),
  );
  text = text.replace(
    /\b((?:Bearer|Basic)\s+)[A-Za-z0-9._~+/=-]+/gi,
    (_m, head) => {
      return head + hit('令牌');
    },
  );
  // scheme://user:password@host
  text = text.replace(
    /\b([a-z][a-z0-9+.-]*:\/\/[^\s:/@]+:)([^\s@/]+)(@)/gi,
    (_m, head, _pass, tail) => head + hit('连接串') + tail,
  );
  // ADO.NET / ODBC 连接串中的口令
  text = text.replace(
    /\b((?:Password|Pwd|Access\s*Key|AccountKey|SharedAccessKey)\s*=\s*)([^;\r\n"']+)/gi,
    (_m, head) => head + hit('连接串'),
  );
  // key: value / key = value / "key": "value"
  const pair = new RegExp(
    `(["']?\\b(?:[a-z0-9]+_)*${KEY_NAME}\\b["']?[ \\t]*[:=][ \\t]*)("(?:\\\\.|[^"\\\\\\r\\n])*"|'(?:\\\\.|[^'\\\\\\r\\n])*'|[^\\s"',;&<>)]+)`,
    'gi',
  );
  text = text.replace(pair, (match, head: string, raw: string) => {
    const quote = /^['"]/.test(raw) ? raw[0] : '';
    const value = quote ? raw.slice(1, -1) : raw;
    if (!value || PLACEHOLDER_VALUES.test(value)) return match;
    return head + quote + hit('口令或令牌') + quote;
  });
  return { text, count, kinds: [...kinds] };
}
