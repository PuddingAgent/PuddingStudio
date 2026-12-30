export const sections = [
  '任务概述',
  '负责人对话',
  '执行记录',
  '交付物',
  '讨论',
  '活动记录',
] as const;
export type Section = (typeof sections)[number];
