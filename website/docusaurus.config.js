// @ts-check
import {themes} from 'prism-react-renderer';

const REPOSITORY = 'https://github.com/aszecsei/catlang';

/** @type {import('@docusaurus/types').Config} */
export default {
  title: 'CatLang',
  tagline: 'A statically typed systems language for game development',
  favicon: 'img/cat.svg',

  url: 'https://aszecsei.github.io',
  baseUrl: '/catlang/',
  organizationName: 'aszecsei',
  projectName: 'catlang',
  trailingSlash: true,

  onBrokenLinks: 'throw',
  onBrokenAnchors: 'throw',
  markdown: {
    // The documents are plain Markdown, which GitHub shows too. `detect` keeps `{` and `<` in them from being read as JSX.
    format: 'detect',
    hooks: {onBrokenMarkdownLinks: 'throw', onBrokenMarkdownImages: 'throw'},
    // The sidebar does not list each RFC, so without this, their pages would have none.
    parseFrontMatter: async (params) => {
      const result = await params.defaultParseFrontMatter(params);
      if (/[\\/]docs[\\/]rfcs[\\/]/.test(params.filePath)) result.frontMatter.displayed_sidebar = 'docs';
      return result;
    },
  },

  presets: [
    [
      'classic',
      /** @type {import('@docusaurus/preset-classic').Options} */
      ({
        docs: {
          path: '../docs',
          routeBasePath: '/',
          sidebarPath: './sidebars.js',
          editUrl: ({docPath}) => `${REPOSITORY}/edit/main/docs/${docPath}`,
        },
        blog: false,
        pages: false,
        theme: {customCss: './src/css/custom.css'},
      }),
    ],
  ],

  themeConfig:
    /** @type {import('@docusaurus/preset-classic').ThemeConfig} */
    ({
      colorMode: {respectPrefersColorScheme: true},
      navbar: {
        title: 'CatLang',
        logo: {alt: '', src: 'img/cat.svg'},
        items: [
          {type: 'doc', docId: 'getting-started', label: 'Get started'},
          {type: 'doc', docId: 'spec', label: 'Language'},
          {type: 'doc', docId: 'std/index', label: 'Standard library'},
          {href: REPOSITORY, label: 'GitHub', position: 'right'},
        ],
      },
      prism: {
        theme: themes.github,
        darkTheme: themes.dracula,
        // A code block without a language contains CatLang, as tools/check_grammar.py expects.
        defaultLanguage: 'catlang',
        additionalLanguages: ['toml', 'ebnf'],
      },
    }),
};
