// https://umijs.org/config/

import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { defineConfig } from '@umijs/max';
import { MOBILE_BREAKPOINT } from '../src/utils/viewport';
import proxy from './proxy';

import routes from './routes';

const { REACT_APP_ENV = 'dev' } = process.env;

/**
 * @name 使用公共路径
 * @description 部署时的路径，如果部署在非根目录下，需要配置这个变量
 * @doc https://umijs.org/docs/api/config#publicpath
 */
const PUBLIC_PATH: string = '/admin/';

// `max dev` 会把开发态产物（无 hash、无 index.html）写到磁盘输出目录。
// 默认与生产共用 dist/ 会破坏 PuddingHostContent.props 的 dist→wwwroot/admin
// 部署链：dist/index.html 消失 → Exists 条件失败不部署，且 MSBuild 增量清理
// 会把已部署的 wwwroot/admin 文件删掉。dev 输出分流到 dist-dev/（gitignore）。
const IS_DEV = process.env.NODE_ENV === 'development';
const OUTPUT_PATH = process.env.PUDDING_ADMIN_OUTPUT_PATH || (IS_DEV ? 'dist-dev' : 'dist');

/**
 * 前端版本信息：版本号 / git 哈希 / 提交时间 / 构建时间。
 *
 * - 版本号真源 = 本目录 `package.json` 的 `version`。见 AGENTS.md「版本号约定」：
 *   **每次修改前端都必须递增该版本号**，并与改动放在同一个 commit 里。
 * - 构建期通过 umi `define` 注入 `__PUDDING_FRONTEND__`，由页面角落的
 *   `FrontendVersionBadge` 展示，用来判断“运行中的实例究竟是哪一个构建”。
 * - 取不到 git（无仓库/受限环境）时不抛错，降级为 unknown，避免构建被环境卡死。
 */
const ADMIN_ROOT = join(__dirname, '..');

/**
 * `root-redirect.js` 的**内容寻址版本**（D11 的交付层修复）。
 *
 * 该文件位于 `public/` 下，构建时**原样发布**；宿主静态中间件只回 `ETag`/`Last-Modified`
 * （**没有 `Cache-Control`**）⇒ 浏览器按启发式新鲜度（≈ `Last-Modified` 距今的 10%，本例可达数天）
 * **直接复用缓存旧副本、连条件请求都不发**。实测：脚本改好并部署后，同一浏览器 reload
 * 仍停在加载壳（旧脚本继续生效）。
 * 因此把**内容哈希**拼进 `<script src>`：内容一变 URL 就变 ⇒ 必然缓存未命中，
 * 且**无需人工维护版本号**（改了内容忘了改版本这种腐化不会发生）。
 * 取不到文件时降级为空串（不抛错，避免构建被环境卡死）。
 */
const readRootRedirectVersion = (): string => {
  try {
    return createHash('sha256')
      .update(
        readFileSync(join(ADMIN_ROOT, 'public', 'scripts', 'root-redirect.js')),
      )
      .digest('hex')
      .slice(0, 8);
  } catch {
    return '';
  }
};

const ROOT_REDIRECT_VERSION = readRootRedirectVersion();


const readAdminPackageVersion = (): string => {
  try {
    const pkg = JSON.parse(
      readFileSync(join(ADMIN_ROOT, 'package.json'), 'utf8'),
    ) as { version?: string };
    return pkg.version ?? '0.0.0';
  } catch {
    return '0.0.0';
  }
};

const readGit = (args: string[]): string => {
  try {
    return execFileSync('git', args, {
      cwd: ADMIN_ROOT,
      encoding: 'utf8',
    }).trim();
  } catch {
    return '';
  }
};

const COMMIT = readGit(['rev-parse', 'HEAD']);

const FRONTEND_BUILD_INFO = {
  version: readAdminPackageVersion(),
  commit: COMMIT,
  commitShort: COMMIT ? COMMIT.slice(0, 7) : 'unknown',
  commitTime: readGit(['log', '-1', '--format=%cI']),
  // 构建时工作树有未提交改动 → 标脏：此时哈希不能代表可复现的交付物
  dirty: readGit(['status', '--porcelain']).length > 0,
  builtAt: new Date().toISOString(),
};

// Mako 默认会把 CodeMirror 的 state/view 提到 Chat 同时请求的 vendors。
// 仅在构建时合并编辑内核的依赖入口，保留外层 React.lazy 分包。
const markdownEditorDependencies = {
  name: 'markdown-editor-dependencies',
  loadInclude: (path: string) =>
    path.replaceAll('\\', '/').endsWith('/components/markdown/codeMirror.ts'),
  async load(path: string) {
    const { build } = require('esbuild') as typeof import('esbuild');
    const output = await build({
      entryPoints: [path], bundle: true, format: 'esm', write: false,
    });
    return { type: 'js', content: output.outputFiles[0].text };
  },
};

export default defineConfig({
  outputPath: OUTPUT_PATH,
  // Load the editor and its workers from this installation, including offline Desktop.
  copy: [{ from: 'node_modules/monaco-editor/min/vs', to: 'monaco/vs' }],

  /**
   * @name 前端构建信息注入
   * @description 供 FrontendVersionBadge 显示版本号/哈希/时间（AGENTS.md 版本号约定）。
   * 传对象而不是 JSON 字符串：umi/mako 会把值再 stringify 一次，预先 stringify
   * 会得到「字符串字面量」（读取端 spread 字符串会变成字符键，徽标静默退化成
   * v0.0.0 · unknown）。读取端已同时兼容对象/字符串两种形态。
   */
  define: {
    __PUDDING_FRONTEND__: FRONTEND_BUILD_INFO as unknown as string,
  },
  /**
   * @name 开启 hash 模式
   * @description 让 build 之后的产物包含 hash 后缀。通常用于增量发布和避免浏览器加载缓存。
   * @doc https://umijs.org/docs/api/config#hash
   */
  hash: true,

  publicPath: PUBLIC_PATH,

  base: '/admin/',

  /**
   * @name 兼容性设置
   * @description 设置 ie11 不一定完美兼容，需要检查自己使用的所有依赖
   * @doc https://umijs.org/docs/api/config#targets
   */
  // targets: {
  //   ie: 11,
  // },
  /**
   * @name 路由的配置，不在路由中引入的文件不会编译
   * @description 只支持 path，component，routes，redirect，wrappers，title 的配置
   * @doc https://umijs.org/docs/guides/routes
   */
  // umi routes: https://umijs.org/docs/routing
  routes,
  /**
   * @name 主题的配置
   * @description 虽然叫主题，但是其实只是 less 的变量设置
   * @doc antd的主题设置 https://ant.design/docs/react/customize-theme-cn
   * @doc umi 的 theme 配置 https://umijs.org/docs/api/config#theme
   */
  theme: { '@pudding-mobile-max': `${MOBILE_BREAKPOINT - 1}px` },
  /**
   * @name moment 的国际化配置
   * @description 如果对国际化没有要求，打开之后能减少js的包大小
   * @doc https://umijs.org/docs/api/config#ignoremomentlocale
   */
  ignoreMomentLocale: true,
  /**
   * @name 代理配置
   * @description 可以让你的本地服务器代理到你的服务器上，这样你就可以访问服务器的数据了
   * @see 要注意以下 代理只能在本地开发时使用，build 之后就无法使用了。
   * @doc 代理介绍 https://umijs.org/docs/guides/proxy
   * @doc 代理配置 https://umijs.org/docs/api/config#proxy
   */
  proxy: proxy[REACT_APP_ENV as keyof typeof proxy],
  /**
   * @name 快速热更新配置
   * @description 一个不错的热更新组件，更新时可以保留 state
   */
  fastRefresh: true,
  //============== 以下都是max的插件配置 ===============
  /**
   * @name 数据流插件
   * @@doc https://umijs.org/docs/max/data-flow
   */
  model: {},
  /**
   * 一个全局的初始数据流，可以用它在插件之间共享数据
   * @description 可以用来存放一些全局的数据，比如用户信息，或者一些全局的状态，全局初始状态在整个 Umi 项目的最开始创建。
   * @doc https://umijs.org/docs/max/data-flow#%E5%85%A8%E5%B1%80%E5%88%9D%E5%A7%8B%E7%8A%B6%E6%80%81
   */
  initialState: {},
  title: 'PuddingStudio',
  /**
   * @name moment2dayjs 插件
   * @description 将项目中的 moment 替换为 dayjs
   * @doc https://umijs.org/docs/max/moment2dayjs
   */
  moment2dayjs: {
    preset: 'antd',
    plugins: ['duration'],
  },
  /**
   * @name 国际化插件
   * @doc https://umijs.org/docs/max/i18n
   */
  locale: {
    // default zh-CN
    default: 'zh-CN',
    antd: true,
    // default true, when it is true, will use `navigator.language` overwrite default
    baseNavigator: true,
  },
  /**
   * @name antd 插件
   * @description 内置了 babel import 插件
   * @doc https://umijs.org/docs/max/antd#antd
   */
  antd: {
    appConfig: {},
    configProvider: {
      theme: {
        cssVar: true,
        token: {
          fontFamily: 'system-ui, "Segoe UI", "Microsoft YaHei UI", sans-serif',
        },
      },
    },
  },
  /**
   * @name 网络请求配置
   * @description 它基于 axios 和 ahooks 的 useRequest 提供了一套统一的网络请求和错误处理方案。
   * @doc https://umijs.org/docs/max/request
   */
  request: {},
  /**
   * @name 权限插件
   * @description 基于 initialState 的权限插件，必须先打开 initialState
   * @doc https://umijs.org/docs/max/access
   */
  access: {},
  /**
   * @name PWA manifest 与移动端视口元信息
   */
  links: [
    { rel: 'manifest', href: `${PUBLIC_PATH}manifest.webmanifest` },
    { rel: 'apple-touch-icon', href: `${PUBLIC_PATH}assets/images/me.png` },
  ],
  metas: [
    {
      name: 'viewport',
      content:
        'width=device-width, initial-scale=1, viewport-fit=cover, interactive-widget=resizes-content',
    },
    { name: 'theme-color', content: '#6d53b6' },
    { name: 'mobile-web-app-capable', content: 'yes' },
    { name: 'apple-mobile-web-app-capable', content: 'yes' },
    { name: 'apple-mobile-web-app-status-bar-style', content: 'default' },
    { name: 'apple-mobile-web-app-title', content: 'PuddingStudio' },
  ],
  /**
   * @name <head> 中额外的 script
   * @description 配置 <head> 中额外的 script
   */
  headScripts: [
    {
      // `?v=` = 脚本内容哈希 ⇒ 改内容即让旧缓存失效（见 ROOT_REDIRECT_VERSION 注释）
      src: `${PUBLIC_PATH}scripts/root-redirect.js${
        ROOT_REDIRECT_VERSION ? `?v=${ROOT_REDIRECT_VERSION}` : ''
      }`,
    },
    // 解决首次加载时白屏的问题
    { src: `${PUBLIC_PATH}scripts/loading.js`, async: true },
  ],
  //================ pro 插件配置 =================
  presets: ['umi-presets-pro'],
  /**
   * @name openAPI 插件的配置
   * @description 基于 openapi 的规范生成serve 和mock，能减少很多样板代码
   * @doc https://pro.ant.design/zh-cn/docs/openapi/
   */
  openAPI: [
    {
      requestLibPath: "import { request } from '@umijs/max'",
      // 或者使用在线的版本
      // schemaPath: "https://gw.alipayobjects.com/os/antfincdn/M%24jrzTTYJN/oneapi.json"
      schemaPath: join(__dirname, 'oneapi.json'),
      mock: false,
    },
    {
      requestLibPath: "import { request } from '@umijs/max'",
      schemaPath:
        'https://gw.alipayobjects.com/os/antfincdn/CA1dOm%2631B/openapi.json',
      projectName: 'swagger',
    },
  ],
  mock: {
    include: ['mock/**/*', 'src/pages/**/_mock.ts'],
  },
  /**
   * @name 是否开启 mako
   * @description 使用 mako 极速研发
   * @doc https://umijs.org/docs/api/config#mako
   */
  mako: {
    plugins: IS_DEV ? [] : [markdownEditorDependencies],
  },
  esbuildMinifyIIFE: true,
  requestRecord: {},
  exportStatic: {},
});
