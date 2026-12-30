// 正文、次要文字、操作与操作上的文字按对提供。浅蓝底上的文字必须随主题切换。
export const light = {
  canvas: '#f7f8fa',
  surface: '#ffffff',
  subtle: '#eef1f5',
  text: '#182230',
  secondary: '#526174',
  tertiary: '#5c6b7a',
  actionSoft: '#eaf0ff',
  border: '#d8dee8',
  action: '#2458d3',
  hover: '#1c4fc6',
  pressed: '#173fa5',
  onAction: '#ffffff',
  danger: '#b42318',
  dangerHover: '#a01b11',
  dangerPressed: '#85140e',
};

export const dark: typeof light = {
  canvas: '#11151b',
  surface: '#1a2029',
  subtle: '#242c37',
  text: '#e8edf4',
  secondary: '#a8b5c7',
  tertiary: '#9aa8bb',
  actionSoft: '#243657',
  border: '#445166',
  action: '#91b3ff',
  hover: '#acc7ff',
  pressed: '#799ff0',
  onAction: '#11151b',
  danger: '#ff9e99',
  dangerHover: '#ffb8b3',
  dangerPressed: '#ff8881',
};

// 保留 Ant 的浮层上下文。子层和下拉菜单基于父层递增。
export const popupBase = 1000;
// 任务编辑器可以从同级的详情弹窗拉起，显式保留其原有顺序。
export const editorLayers = {
  drawer: popupBase + 50,
  confirm: popupBase + 100,
};

export function buttonTokens(palette: typeof light) {
  return {
    primaryColor: palette.onAction,
    defaultHoverColor: palette.hover,
    defaultActiveColor: palette.pressed,
    dangerColor: palette.onAction,
    colorError: palette.danger,
    colorErrorHover: palette.dangerHover,
    colorErrorActive: palette.dangerPressed,
    colorPrimary: palette.action,
    colorPrimaryHover: palette.hover,
    colorPrimaryActive: palette.pressed,
    colorLink: palette.action,
    colorLinkHover: palette.hover,
    colorLinkActive: palette.pressed,
  };
}
