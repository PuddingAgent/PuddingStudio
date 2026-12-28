import { createStyles } from 'antd-style';

export const usePreviewStyles = createStyles(({ css, token }) => ({
  surface: css`
    container-type: inline-size;
    display: flex;
    flex-direction: column;
    height: 100%;
    background: ${token.colorBgContainer};
    color: ${token.colorText};
  `,
  header: css`
    display: flex;
    align-items: center;
    gap: 12px;
    padding: 14px 18px 14px 24px;
    border-bottom: 1px solid ${token.colorBorderSecondary};
    @container (max-width: 470px) {
      flex-wrap: wrap;
      gap: 6px;
      padding: 12px 14px 6px;
    }
  `,
  identity: css`
    display: flex;
    align-items: center;
    min-width: 0;
    gap: 12px;
    flex: 1;
    @container (max-width: 470px) { flex-basis: 100%; }
  `,
  icon: css`
    display: grid;
    place-items: center;
    flex: none;
    width: 38px;
    height: 38px;
    font-size: 20px;
    border-radius: 10px;
    color: ${token.colorPrimary};
    background: ${token.colorPrimaryBg};
  `,
  name: css`
    font-size: 16px;
    font-weight: 600;
    line-height: 24px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  `,
  meta: css`
    color: ${token.colorTextSecondary};
    font-size: 12px;
    line-height: 20px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  `,
  actions: css`
    margin-left: auto;
    display: flex;
    align-items: center;
    gap: 4px;
    flex-wrap: wrap;
    & .ant-typography-copy {
      width: 32px;
      height: 32px;
      border-radius: 6px;
      margin: 0;
      font-size: 16px;
      color: ${token.colorText};
      &:hover { background: ${token.colorFillTertiary}; }
    }
  `,
  toolbar: css`
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: 8px;
    padding: 8px 14px;
    border-bottom: 1px solid ${token.colorBorderSecondary};
    background: ${token.colorFillQuaternary};
  `,
  body: css`
    flex: 1;
    min-height: 0;
    overflow: auto;
    & pre code { font-family: inherit; }
  `,
  loading: css`
    display: block;
    padding: 64px;
  `,
  archive: css`
    width: 100%;
    border-spacing: 0;
    font-variant-numeric: tabular-nums;
    & caption, & th, & td {
      padding: 9px clamp(6px, 2cqw, 18px);
      text-align: left;
      border-bottom: 1px solid ${token.colorBorderSecondary};
    }
    & caption { caption-side: top; color: ${token.colorTextSecondary}; }
    & th { position: sticky; top: 0; background: ${token.colorBgElevated}; }
    & td:first-child { white-space: pre-wrap; overflow-wrap: anywhere; }
    & :is(th, td):not(:first-child) { width: 1%; text-align: right; white-space: nowrap; }
  `,
  code: css`
    && {
      margin: 0;
      height: 100%;
      display: flex;
      flex-direction: column;
      border-radius: 0;
    }
    & pre {
      flex: 1;
      overflow: auto;
      line-height: 1.7;
      tab-size: 4;
      white-space: pre;
    }
    & .ant-typography-copy { color: #8ccaff; }
  `,
  text: css`
    box-sizing: border-box;
    max-width: 960px;
    margin: 0 auto;
    padding: clamp(16px, 4cqw, 40px);
    font: 15px/1.8 'Cascadia Code', Consolas, monospace;
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    tab-size: 4;
  `,
  image: css`
    container-type: size;
    display: grid;
    place-items: center;
    height: 100%;
    padding: 16px;
    box-sizing: border-box;
    background: ${token.colorFillQuaternary};
    grid-template: minmax(0, 1fr) / minmax(0, 1fr);
    & > span { display: block; max-width: 100%; }
    & img {
      display: block;
      max-width: 100%;
      max-height: 100cqh;
      object-fit: contain;
    }
  `,
}));
