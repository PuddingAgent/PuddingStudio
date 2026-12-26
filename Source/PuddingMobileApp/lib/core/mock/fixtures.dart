import '../config/models.dart';

const people = <Json>[
  {
    'agentId': 'atlas',
    'name': '架构助手',
    'sourceKind': 'cli',
    'status': 'idle',
    'summary': '等你确认模型池策略',
    'unread': 2,
  },
  {
    'agentId': 'luna',
    'name': '发布助手',
    'sourceKind': 'api',
    'status': 'busy',
    'summary': '正在整理验收报告',
    'unread': 1,
  },
  {
    'agentId': 'ink',
    'name': '文档助手',
    'sourceKind': 'api',
    'status': 'offline',
    'summary': '文档目录已更新',
  },
];
const templates = <Json>[
  {'templateId': 'standard', 'name': '标准研发 · 五阶段'},
  {'templateId': 'quick', 'name': '快速交付 · 实施与验证'},
];
const pools = <Json>[
  {'poolId': 'code', 'name': '编码优先', 'memberCount': 3, 'allowCodeWrite': true},
  {
    'poolId': 'review',
    'name': '只读审阅',
    'memberCount': 2,
    'allowCodeWrite': false,
  },
];

Json sampleInbox(String ws) {
  Json base(int i) => {
        'workspaceId': ws,
        'agentId': people[i]['agentId'],
        'agentName': people[i]['name'],
        'agentSourceKind': people[i]['sourceKind'],
        'sessionId': '$ws-${people[i]["agentId"]}',
        'taskId': 't1',
        'createdAtUtc': DateTime.now()
            .toUtc()
            .subtract(Duration(minutes: i + 3))
            .toIso8601String(),
      };
  return {
    'questions': [
      {
        ...base(0),
        'questionId': 'q1',
        'title': '确认模型池写入策略',
        'description': '请选择 **编码阶段** 的模型权限。',
        'images': [
          {'url': 'mock:pool', 'caption': '调度配置预览'},
        ],
        'status': 'pending',
        'questions': [
          {
            'id': 'scope',
            'kind': 'single_select',
            'prompt': '哪些模型可以写入代码？',
            'required': true,
            'options': [
              {'id': 'cli', 'label': '仅命令行模型'},
              {'id': 'both', 'label': '按调度策略选择', 'recommended': true},
            ],
          },
          {
            'id': 'channels',
            'kind': 'multi_select',
            'prompt': '通过哪些渠道提醒？',
            'options': [
              {'id': 'app', 'label': '手机 App', 'recommended': true},
              {'id': 'feishu', 'label': '飞书'},
            ],
          },
          {
            'id': 'remarks',
            'kind': 'free_text',
            'prompt': '补充说明',
            'placeholder': '例如优先保证稳定性',
          },
        ],
      },
      {
        ...base(1),
        'questionId': 'q2',
        'title': '确定发布窗口',
        'status': 'pending',
        'description': '我会把时间写入发布计划。',
        'questions': [
          {
            'id': 'time',
            'kind': 'free_text',
            'prompt': '什么时候发布？',
            'required': true,
            'placeholder': '例如周五晚上八点',
          },
        ],
      },
    ],
    'approvals': [
      {
        ...base(0),
        'approvalId': 'a1',
        'toolName': 'dotnet test',
        'riskLevel': 'medium',
        'summary': '运行工作区单元测试',
        'scope': 'worktree/Tests',
        'command': 'dotnet test Tests --no-restore',
      },
      {
        ...base(1),
        'approvalId': 'a2',
        'toolName': '部署',
        'riskLevel': 'high',
        'summary': '将当前版本发布到生产环境',
        'scope': '生产环境 · 华东区',
        'command': 'deploy --env production --release r42',
      },
    ],
    'taskConfirmations': [
      {
        ...base(0),
        'confirmationId': 'c1',
        'stageKey': 'plan',
        'taskTitle': '移动端首版交付',
        'stageId': 'plan',
        'summary': '接口与里程碑已核对',
        'branch': 'feat/mobile',
        'headCommit': 'd92aa7',
        'checked': 2,
        'total': 2,
        'status': 'waiting_human',
        'version': 1,
        'taskVersion': 1,
      },
    ],
    'approvalHotspots': [
      {
        'hotspotId': 'h1',
        'toolName': 'dotnet test',
        'scope': 'worktree/Tests',
        'count': 4,
      },
    ],
    'blockedAlerts': [
      {'alertId': 'b1', 'title': '等待前置任务完成', 'taskId': 't3'},
    ],
  };
}

List<Json> sampleTasks() => [
      for (final (i, title)
          in ['移动端首版交付', '完成接口评审', '验证设备推送', '整理上线说明'].indexed)
        {
          'taskId': 't${i + 1}',
          'displayKey': ['#438', '#438_06', '#438_07', '#439'][i],
          'workItemKind': i == 1 || i == 2 ? 'defect' : 'task',
          if (i == 1 || i == 2) 'defectSeverity': i == 1 ? 'critical' : 'major',
          'title': title,
          'priority': 'P$i',
          'status': ['waiting_human', 'completed', 'blocked', 'running'][i],
          'version': 1,
          'taskType': 'general',
          'moduleId': i == 3 ? '文档' : '客户端',
          'milestoneId': '首版',
          'description': '完成 **$title** 并记录验证结果。',
          'acceptanceCriteria': '通过验收清单',
          'preferredAgentId': people[i % 2]['agentId'],
          'poolId': 'code',
          'poolName': '编码优先',
          'dispatchPolicyTemplateId': 'standard',
          'stageKey': 'plan',
          if (i == 1 || i == 2) 'parentTaskId': 't1',
          if (i == 2) 'blockerReason': '等待前置工作',
        },
    ];

List<Json> sampleStages() => [
      for (final (index, key) in stages.keys.indexed)
        {
          'stageId': key,
          'stageKey': key,
          'version': 1,
          'status': index == 0
              ? 'passed'
              : index == 1
                  ? 'waiting_human'
                  : 'pending',
          'summary': index == 0
              ? '需求范围已确认'
              : index == 1
                  ? '计划已提交，请复核'
                  : '尚未开始',
          'allowedPoolIds': ['code'],
          'checklist': [
            for (final label in ['核对目标', '记录结果'])
              {'itemId': label, 'title': label, 'checked': index < 2},
          ],
        },
    ];
