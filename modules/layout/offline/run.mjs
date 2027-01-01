import {readFile} from 'node:fs/promises';
import {readFileSync} from 'node:fs';
import {LatencyOptimisedTranslator} from './translator.mjs';

const origin = 'https://offline.invalid/';
const registry = {};
const names = new Set();
for (const pair of ['enru', 'ruen']) {
  registry[pair] = {
    model: {name: `model.${pair}.intgemm.alphas.bin`},
    lex: {name: `lex.50.50.${pair}.s2t.bin`},
    vocab: {name: `vocab.${pair}.spm`}
  };
  for (const file of Object.values(registry[pair])) {
    names.add(file.name);
    file.name = origin + file.name;
  }
}

// Bergamot's loader uses the fetch interface. Only the six verified local
// model files and the in-memory registry are available through this adapter.
globalThis.fetch = async address => {
  const url = new URL(address);
  const name = url.pathname.slice(1);
  if (url.origin !== 'https://offline.invalid' || url.search || url.hash)
    throw new Error('Offline translation requires local files.');
  if (name === 'registry.json') return Response.json(registry);
  if (!names.has(name)) throw new Error('Unknown local model.');
  return new Response(await readFile(new URL(name, import.meta.url)));
};

let translator;
try {
  const request = JSON.parse(readFileSync(0, 'utf8'));
  if (!['ru', 'en'].includes(request.from) || !['ru', 'en'].includes(request.to) ||
      request.from === request.to || typeof request.text !== 'string' || request.text.length > 8000)
    throw new Error('Invalid offline translation request.');
  translator = new LatencyOptimisedTranslator({registryUrl: origin + 'registry.json', pivotLanguage: null});
  const result = await translator.translate({...request, html: false});
  await new Promise((resolve, reject) => {
    process.stdout.write(result.target.text, 'utf8', error => error ? reject(error) : resolve());
  });
} catch {
  // The host reports a generic failure. Never log the input text.
  process.exit(1);
} finally {
  if (translator) translator.delete();
}
