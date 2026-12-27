// @ts-check

/** @type {import('@docusaurus/plugin-content-docs').SidebarsConfig} */
export default {
  docs: [
    {type: 'doc', id: 'index', label: 'Introduction'},
    {type: 'doc', id: 'getting-started', label: 'Getting Started'},
    {type: 'doc', id: 'tour', label: 'Tour of the Language'},
    {type: 'doc', id: 'packages', label: 'Packages'},
    {
      type: 'category',
      label: 'Language',
      collapsed: false,
      items: [
        {type: 'doc', id: 'spec', label: 'Specification'},
        {type: 'doc', id: 'builtins', label: 'Built-in Names'},
        {type: 'doc', id: 'grammar', label: 'Grammar'},
      ],
    },
    {
      type: 'category',
      label: 'Standard Library',
      collapsed: false,
      link: {type: 'doc', id: 'std/index'},
      items: [
        'std/iterators',
        'std/list',
        'std/hash-map',
        'std/memory',
        'std/text',
        'std/input-output',
        'std/files',
        'std/processes',
        'std/time',
        'std/platform',
        'std/hardware',
        'std/terminal',
        'std/math',
        'std/random',
        'std/threads',
        'std/c',
        'std/testing',
      ],
    },
    {type: 'doc', id: 'math', label: 'Math Library'},
    // The page lists the RFCs, so they have no entries of their own.
    {type: 'doc', id: 'rfcs/index', label: 'RFCs'},
  ],
};
