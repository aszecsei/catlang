// Replaces the file of the same name in @docusaurus/theme-classic, to add CatLang to the languages that it loads.
import includeLanguages from '@theme-original/prism-include-languages';
import addCatLang from '../prism/catlang';

export default function prismIncludeLanguages(Prism) {
  includeLanguages(Prism);
  addCatLang(Prism);
}
