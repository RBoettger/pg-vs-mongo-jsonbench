// Conferencia independente dos documentos de exemplo, por um parser que nao e o
// que os gerou. Se o System.Text.Json e o V8 concordam, o JSON e valido de verdade.
//
//   node scripts/validate-samples.js
//
// Regenerar os exemplos: Bench gen-sample --level L1 --index 0
//
// NAO confere chave duplicada: o JSON.parse do V8 descarta duplicatas em
// silencio, entao aqui seria impossivel detectar. Quem cobre isso e o
// DocGenTests.ChavesEmOrdemAlfabeticaESemDuplicatas, porque o JsonDocument do
// .NET PRESERVA propriedades repetidas na enumeracao.
const fs = require('fs');
const path = require('path');

let bad = 0;

// O jsonb normaliza e deduplica chaves; o BSON preserva ordem. Emitir em ordem
// alfabetica neutraliza a diferenca na origem, e e o que permite afirmar que as
// duas engines recebem dados semanticamente identicos.
function checkOrder(obj, where) {
  if (obj === null || typeof obj !== 'object') return;
  if (Array.isArray(obj)) {
    obj.forEach((v, i) => checkOrder(v, where + '[' + i + ']'));
    return;
  }
  const keys = Object.keys(obj);
  for (let i = 1; i < keys.length; i++) {
    if (!(keys[i - 1] < keys[i])) {
      console.log(`  FORA DE ORDEM em ${where}: '${keys[i - 1]}' antes de '${keys[i]}'`);
      bad++;
    }
  }
  for (const k of keys) checkOrder(obj[k], where + '.' + k);
}

function objectDepth(o) {
  if (o === null || typeof o !== 'object') return 0;
  const vals = Array.isArray(o) ? o : Object.values(o);
  if (vals.length === 0) return 0;
  return (Array.isArray(o) ? 0 : 1) + Math.max(...vals.map(objectDepth));
}

// Contagem de folhas: e o que decide o custo de parse de jsonb e o tamanho de um
// GIN sobre o documento inteiro. Ver docs/exemplos/README.md.
function leaves(o) {
  if (o === null || typeof o !== 'object') return 1;
  const vals = Array.isArray(o) ? o : Object.values(o);
  return vals.reduce((a, v) => a + leaves(v), 0);
}

const dir = path.join(__dirname, '..', 'docs', 'exemplos');

for (const lvl of ['l1', 'l2', 'l3']) {
  const text = fs.readFileSync(path.join(dir, lvl + '-compacto.json'), 'utf8').trim();

  let o;
  try {
    o = JSON.parse(text);
  } catch (e) {
    console.log(`${lvl.toUpperCase()}: JSON INVALIDO -> ${e.message}`);
    bad++;
    continue;
  }

  // Acento viraria 2 bytes em UTF-8 e o tamanho em disco deixaria de bater com o
  // comprimento da string, baguncando o orcamento de bytes do gerador.
  const nonAscii = [...text].filter(c => c.charCodeAt(0) > 126 || c.charCodeAt(0) < 32);

  console.log(
    `${lvl.toUpperCase()}: valido | ${text.length} bytes | ` +
    `chaves raiz ${Object.keys(o).length} | profundidade ${objectDepth(o)} | ` +
    `folhas ${leaves(o)} | nao-ASCII ${nonAscii.length}`);
  console.log(`  raiz: ${Object.keys(o).join(', ')}`);
  console.log(
    `  items ${o.items.length} | tags ${o.tags.length} | ` +
    `metadata ${Object.keys(o.metadata).length} | notes ${o.notes.length}B ` +
    `(${(o.notes.length / text.length * 100).toFixed(1)}%)`);

  // Caminhos que as consultas Q1-Q10 percorrem. Tem de existir nos TRES niveis,
  // senao as consultas nao sao comparaveis ao longo do eixo de complexidade.
  const need = [
    ['_id', o._id],
    ['status', o.status],
    ['created_at', o.created_at],
    ['channel', o.channel],
    ['tags[0]', o.tags && o.tags[0]],
    ['customer.address.city', o.customer && o.customer.address && o.customer.address.city],
    ['items[0].sku', o.items && o.items[0] && o.items[0].sku],
    ['total_cents', o.total_cents],
  ];
  for (const [p, v] of need) {
    if (v === undefined || v === null) {
      console.log(`  FALTA o caminho consultado: ${p}`);
      bad++;
    }
  }

  // inteiro, nao decimal: evita a assimetria entre o double do BSON e o numeric
  // do jsonb
  if (!Number.isInteger(o.total_cents)) { console.log('  total_cents nao e inteiro'); bad++; }

  // created_at como string: em ISO-8601 UTC a ordem lexicografica E a cronologica
  if (!/^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}[.][0-9]{3}Z$/.test(o.created_at)) {
    console.log(`  created_at fora do formato ISO-8601 fixo: ${o.created_at}`);
    bad++;
  }

  checkOrder(o, '$');
  if (nonAscii.length > 0) bad++;
}

console.log();
if (bad === 0) {
  console.log('OK: ordem alfabetica, ASCII puro, caminhos consultados presentes e');
  console.log('    tipos corretos, em todos os niveis de aninhamento.');
} else {
  console.log(`FALHOU: ${bad} problema(s).`);
  process.exit(1);
}
