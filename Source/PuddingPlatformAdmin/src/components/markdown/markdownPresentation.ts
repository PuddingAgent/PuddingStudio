import type { ExtraProps, Options } from 'react-markdown';

type Element = NonNullable<ExtraProps['node']>;
type Child = Element['children'][number];

// 任务中的 HTML 保留为文字，不让它改变段落和图片布局。
export const literalHtml: Options['remarkRehypeOptions'] = {
  handlers: {
    html: (_state, node) => ({ type: 'text', value: node.value }),
  },
};

// 只在正文文本节点中包裹 emoji，不碰链接地址、图片 alt、公式和代码。
function wrapEmoji(node: Child): Child | Child[] {
  if (node.type !== 'text') return node;
  const parts = node.value.split(
    /((?:\p{Extended_Pictographic}|\uFE0F|\u200D)+)/gu,
  );
  if (parts.length === 1) return node;
  return parts.map<Child>((value, index) => {
    const text = { type: 'text', value } as const;
    return index % 2
      ? {
          type: 'element',
          tagName: 'span',
          properties: { dataMdEmoji: '' },
          children: [text],
        }
      : text;
  });
}

function isSpace(node: Child) {
  return (
    (node.type === 'text' && !node.value.trim()) ||
    (node.type === 'element' && node.tagName === 'br')
  );
}

// 将相邻的纯图片段与同段连续图片合并。文字、标题、列表边界不会成为网格单元格。
function pictures(node: Child): Element[] | undefined {
  if (node.type !== 'element') return;
  if (node.tagName === 'img') return [node];
  if (node.tagName !== 'p') return;
  const items = node.children.filter((child) => !isSpace(child));
  if (
    items.length &&
    items.every(
      (child): child is Element =>
        child.type === 'element' && child.tagName === 'img',
    )
  )
    return items;
  return undefined;
}

function decorate(parent: Pick<Element, 'children'>) {
  const children: Child[] = [];
  let images: Element[] = [];
  let run: Child[] = [];
  let block = false;
  function flush() {
    if (!run.length) return;
    if (images.length < 2) {
      children.push(...run);
    } else {
      children.push({
        type: 'element',
        tagName: block ? 'div' : 'span',
        properties: { className: ['pudding-picture-grid'] },
        children: images,
      });
    }
    run = [];
    images = [];
    block = false;
  }
  for (const node of parent.children) {
    const group = pictures(node);
    if (group) {
      if (node.type === 'element' && node.tagName === 'p') block = true;
      run.push(node);
      images.push(...group);
      continue;
    }
    if (images.length && isSpace(node)) {
      run.push(node);
      continue;
    }
    flush();
    if (
      node.type === 'element' &&
      node.tagName !== 'code' &&
      node.tagName !== 'pre'
    ) {
      decorate(node);
    }
    children.push(node);
  }
  flush();
  parent.children = children.flatMap(wrapEmoji);
}

// 在消毒之后、KaTeX 之前运行。只创建本地固定的标签和样式，不拼接 HTML。
export function rehypePresentation() {
  return decorate;
}
