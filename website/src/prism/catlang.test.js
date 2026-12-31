// Checks how CatLang code is colored. `npm test` runs it.

import assert from 'node:assert/strict';
import test from 'node:test';
import Prism from 'prismjs';
import addCatLang from './catlang.js';

addCatLang(Prism);

/** The kinds that a word has in a piece of code, in order. A word without a color is `plain`. */
const kindsOf = (word, code) =>
  Prism.tokenize(code, Prism.languages.catlang).flatMap((token) => {
    if (token.content === word) return [token.type];
    return typeof token === 'string' ? (token.match(new RegExp(`\\b${word}\\b`, 'g')) ?? []).map(() => 'plain') : [];
  });

test('`thread` is a keyword only in `global thread var`', () => {
  assert.deepEqual(kindsOf('thread', 'global thread var x = 1'), ['keyword']);
  assert.deepEqual(kindsOf('thread', 'private global  thread\n  var x = 1'), ['keyword']);
  assert.deepEqual(kindsOf('thread', 'let thread = 1'), ['plain']);
  assert.deepEqual(kindsOf('thread', 'global var thread = 1'), ['plain']);
  assert.deepEqual(kindsOf('thread', 'thread.join()'), ['plain']);
});

test('the words around `thread` are still keywords', () => {
  assert.deepEqual(kindsOf('global', 'global thread var x = 1'), ['keyword']);
  assert.deepEqual(kindsOf('var', 'global thread var x = 1'), ['keyword']);
});
