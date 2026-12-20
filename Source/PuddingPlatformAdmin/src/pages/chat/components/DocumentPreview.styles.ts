import { createStyles } from 'antd-style';

export const useDocumentStyles = createStyles(({ css, token }) => ({
  root: css`
    display: flex;
    flex-direction: column;
    height: 100%;
    container-type: inline-size;
  `,
  layout: css`
    display: flex;
    flex: 1;
    min-height: 0;
    @container (max-width: 879px) { flex-direction: column; }
  `,
  toggle: css`
    display: none;
    @container (max-width: 879px) {
      display: flex;
      align-items: center;
      gap: 8px;
      padding: 8px 18px;
      color: ${token.colorTextSecondary};
      font: inherit;
      cursor: pointer;
      background: ${token.colorFillQuaternary};
      border: 0;
      &:hover { color: ${token.colorPrimary}; }
    }
  `,
  outline: css`
    box-sizing: border-box;
    flex: 0 0 clamp(200px, 21cqw, 264px);
    overflow: auto;
    padding: 20px 12px;
    border-right: 1px solid ${token.colorBorderSecondary};
    background: ${token.colorFillQuaternary};
    @container (max-width: 879px) {
      display: none;
      flex: 0 1 auto;
      max-height: 40%;
      padding: 0 8px 8px;
      border: 0;
    }
  `,
  expanded: css`
    && { display: block; }
  `,
  caption: css`
    padding: 0 10px 10px;
    font-weight: 600;
    color: ${token.colorText};
    @container (max-width: 879px) { display: none; }
  `,
  item: css`
    display: block;
    box-sizing: border-box;
    width: 100%;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
    text-align: left;
    border: 0;
    background: transparent;
    color: ${token.colorTextSecondary};
    cursor: pointer;
    font: inherit;
    font-size: 13px;
    line-height: 22px;
    padding: 6px 10px;
    border-radius: 6px;
    &:hover, &:focus-visible {
      color: ${token.colorPrimaryText};
      background: ${token.colorPrimaryBg};
    }
  `,
  scroller: css`
    min-width: 0;
    min-height: 0;
    flex: 1;
    overflow: auto;
    overscroll-behavior: contain;
    padding: clamp(20px, 3cqw, 40px) clamp(18px, 4cqw, 56px) 64px;
  `,
  article: css`
    max-width: 840px;
    margin: 0 auto;
    font-size: 16px;
    line-height: 1.85;
    overflow-wrap: anywhere;
    color: ${token.colorText};
    & :is(h1, h2, h3, h4, h5, h6) {
      color: ${token.colorTextHeading};
      font-weight: 600;
      line-height: 1.4;
      margin: 1.6em 0 0.65em;
      scroll-margin-top: 24px;
    }
    & h1 { font-size: clamp(24px, 3cqw, 30px); }
    & h2 { font-size: 23px; }
    & h3 { font-size: 19px; }
    & :is(h4, h5, h6) { font-size: 16px; }
    & > :first-child { margin-top: 0; }
    & p, & ul, & ol { margin: 0 0 1em; }
    & ul, & ol { padding-left: 1.6em; }
    & li + li { margin-top: 0.3em; }
    & img { max-width: 100%; height: auto; }
    & blockquote {
      margin: 1em 0;
      padding: 10px 16px;
      border-left: 3px solid ${token.colorPrimaryBorder};
      background: ${token.colorFillQuaternary};
      & > :last-child { margin-bottom: 0; }
    }
    & pre, & code { font-family: 'Cascadia Code', Consolas, monospace; }
    & :not(pre) > code {
      border-radius: 4px;
      background: ${token.colorFillTertiary};
      padding: 2px 5px;
      font-size: 0.9em;
    }
    & pre, & table {
      display: block;
      max-width: 100%;
      box-sizing: border-box;
      overflow-x: auto;
      margin: 1em 0;
      font-size: 14px;
      line-height: 1.65;
    }
    & pre {
      padding: 16px;
      tab-size: 4;
      white-space: pre;
      border-radius: 8px;
      background: ${token.colorFillQuaternary};
    }
    & table { border-collapse: collapse; }
    & th, & td {
      padding: 9px 14px;
      vertical-align: top;
      min-width: 6em;
      border: 1px solid ${token.colorBorderSecondary};
    }
    & th { white-space: nowrap; background: ${token.colorFillTertiary}; }
  `,
}));
