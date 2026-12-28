// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

// Fork only: Renato's version's report service (src/fork-reports.js) end to end against a
// fake GitHub: the issue on the public fork, the dump in the private repository's release.
import { test, beforeEach } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { generateKeyPairSync } from 'node:crypto';
import { deflateRawSync } from 'node:zlib';
import worker, { zipEntries, zipText, titleFor, MAX_META } from '../src/fork-reports.js';
import { listEntries } from '../src/zip.js';

const fixture = name => new Uint8Array(readFileSync(new URL('./fixtures/' + name, import.meta.url)));
const dump = fixture('dump.zip');
const notDump = fixture('not-a-dump.zip');
const emailDump = fixture('dump-email.zip'); // + contact.txt
const attachedDump = fixture('dump-attachments.zip'); // + 2 attachments
// Another report: the dump with a zip comment, so its end (and the report it is) differs.
const another = (bytes, k) => {
  const note = new TextEncoder().encode('report ' + k);
  const out = new Uint8Array(bytes.length + note.length);
  out.set(bytes);
  out.set(note, bytes.length);
  new DataView(out.buffer).setUint16(bytes.length - 2, note.length, true); // the comment's length, EOCD's last field
  return out;
};

const { privateKey } = generateKeyPairSync('rsa', { modulusLength: 2048 });
let env, github;

beforeEach(() => {
  env = {
    GITHUB_REPO: 'renato/fork', DUMPS_REPO: 'renato/reports', GITHUB_APP_ID: '1',
    GITHUB_APP_KEY: privateKey.export({ type: 'pkcs1', format: 'pem' }),
  };
  github = {
    up: true, issuesUp: true, issues: [], users: ['renatorgr'], compared: [], standing: {},
    releases: [], files: [], deleted: [], labels: [], issueAnswerLost: false, unauthorized: [], issueLists: 0,
  };
  globalThis.fetch = async (url, init = {}) => {
    const u = new URL(url), method = init.method || 'GET';
    const reply = (status, body) => new Response(JSON.stringify(body), { status });
    if (!github.up) return reply(503, { message: 'down' });
    // As GitHub: the App's own calls carry its JWT, everything else the installation's token.
    const auth = (init.headers || {}).Authorization || '';
    const appCall = u.pathname === '/repos/renato/fork/installation' || u.pathname === '/app/installations/7/access_tokens';
    if (appCall ? !/^Bearer [\w-]+\.[\w-]+\.[\w-]+$/.test(auth) : auth !== 'Bearer t') {
      github.unauthorized.push(method + ' ' + u.pathname);
      return reply(401, { message: 'Bad credentials' });
    }
    if (u.pathname === '/repos/renato/fork/installation') return reply(200, { id: 7 });
    if (u.pathname === '/app/installations/7/access_tokens') return reply(201, { token: 't', expires_at: new Date(Date.now() + 3600e3).toISOString() });
    if (u.pathname === '/repos/renato/fork/issues' && method === 'POST') {
      if (!github.issuesUp) return reply(502, { message: 'bad gateway' });
      const n = 600 + github.issues.length;
      github.issues.push({ number: n, ...JSON.parse(init.body), updated_at: new Date().toISOString() });
      // GitHub made it and the answer was lost on the way back.
      if (github.issueAnswerLost) return reply(502, { message: 'bad gateway' });
      return reply(201, { number: n, html_url: `https://github.com/renato/fork/issues/${n}` });
    }
    if (u.pathname === '/repos/renato/fork/issues' && method === 'GET') {
      github.issueLists++;
      const since = u.searchParams.get('since'), page = +u.searchParams.get('page'), per = +u.searchParams.get('per_page');
      return reply(200, github.issues.filter(i => !since || i.updated_at >= since).slice((page - 1) * per, page * per));
    }
    const cmp = /^\/repos\/renato\/fork\/compare\/([^.]+)\.\.\.([0-9a-f]+)$/.exec(u.pathname);
    if (cmp) {
      github.compared.push(cmp[1] + '...' + cmp[2]);
      const status = github.standing[cmp[1]];
      return status ? reply(200, { status }) : reply(404, { message: 'Not Found' });
    }
    const user = /^\/users\/([^/]+)$/.exec(u.pathname);
    if (user) return github.users.includes(user[1]) ? reply(200, { login: user[1] }) : reply(404, { message: 'Not Found' });
    // The private repository's releases and their files.
    const tag = /^\/repos\/renato\/reports\/releases\/tags\/(.+)$/.exec(u.pathname);
    if (tag) {
      const r = github.releases.find(x => x.tag_name === tag[1]);
      return r ? reply(200, r) : reply(404, { message: 'Not Found' });
    }
    if (u.pathname === '/repos/renato/reports/releases' && method === 'POST') {
      const r = { id: 90 + github.releases.length, ...JSON.parse(init.body) };
      github.releases.push(r);
      return reply(201, r);
    }
    const list = /^\/repos\/renato\/reports\/releases\/(\d+)\/assets$/.exec(u.pathname);
    if (list && u.host === 'uploads.github.com' && method === 'POST') {
      const bytes = new Uint8Array(await init.body.arrayBuffer());
      const f = {
        id: 500 + github.files.length, release: +list[1], name: u.searchParams.get('name'),
        label: u.searchParams.get('label'), bytes, type: init.headers['Content-Type'], created_at: new Date().toISOString(),
        browser_download_url: `https://github.com/renato/reports/releases/download/x/${u.searchParams.get('name')}`,
      };
      github.files.push(f);
      return reply(201, f);
    }
    if (list && method === 'GET') {
      const page = +u.searchParams.get('page'), per = +u.searchParams.get('per_page');
      return reply(200, github.files.filter(f => f.release === +list[1]).slice((page - 1) * per, page * per));
    }
    const asset = /^\/repos\/renato\/reports\/releases\/assets\/(\d+)$/.exec(u.pathname);
    if (asset && method === 'DELETE') {
      github.deleted.push(+asset[1]);
      github.files = github.files.filter(f => f.id !== +asset[1]);
      return new Response(null, { status: 204 });
    }
    if (asset && method === 'PATCH') {
      const f = github.files.find(x => x.id === +asset[1]);
      Object.assign(f, JSON.parse(init.body));
      return reply(200, f);
    }
    return reply(404, {});
  };
});

const META = { title: '', description: '', github: 'renatorgr', platform: 'Windows' };

function post(bytes, meta = META, ip = '203.0.113.5') {
  const form = new FormData();
  form.set('meta', JSON.stringify(meta));
  form.set('dump', new Blob([bytes], { type: 'application/zip' }), 'bugreport.zip');
  return worker.fetch(new Request('https://w.example/v1/reports', {
    method: 'POST', body: form, headers: { 'CF-Connecting-IP': ip },
  }), env);
}

test('a dump goes to the private repository and its issue to the fork', async () => {
  const res = await post(dump, { ...META, title: 'Sections stay on in the headland', description: 'At the end of pass 12.' });
  assert.equal(res.status, 201);
  assert.deepEqual(await res.json(), { issue: 600, url: 'https://github.com/renato/fork/issues/600' });
  const [file] = github.files;
  assert.deepEqual(file.bytes, dump, 'the dump as it came');
  assert.equal(file.type, 'application/zip');
  assert.match(file.name, /^\d{4}-\d{2}-\d{2}-[0-9a-f]{16}\.zip$/);
  assert.match(file.label, /^issue #600, from [0-9a-f]{16}, report [0-9a-f]{16}$/);
  const month = new Date().toISOString().slice(0, 7);
  assert.equal(github.releases[0].tag_name, `reports-${month}`);
  assert.equal(github.releases[0].prerelease, true);
  const issue = github.issues[0];
  assert.equal(issue.title, 'Sections stay on in the headland');
  assert.deepEqual(issue.labels, ['bug', 'auto-report']);
  assert.match(issue.body, /^At the end of pass 12\./);
  assert.match(issue.body, /App Version: 1\.0\.0\.0/);
  assert.doesNotMatch(issue.body, /FARM-PC/);
  assert.ok(issue.body.includes(`Dump: ${file.browser_download_url} (private`));
  assert.match(issue.body, /by @renatorgr\.$/);
  assert.deepEqual(github.unauthorized, [], 'every call to GitHub carried its credentials');
});

test('one release a month: the second report goes into the first one\'s', async () => {
  assert.equal((await post(dump)).status, 201);
  assert.equal((await post(attachedDump)).status, 201);
  assert.equal(github.releases.length, 1);
  assert.equal(github.files.length, 2);
  assert.notEqual(github.files[0].name, github.files[1].name);
});

test('no title or description needed: the issue is named from what there is', async () => {
  const now = new Date('2026-12-04T22:41:09Z');
  assert.equal(titleFor({ title: '', description: '', platform: 'Windows' }, now), 'Bug report from Windows, 2026-12-04 22:41 UTC');
  assert.equal(titleFor({ title: '', description: 'U-turn went the wrong way\nthen stopped', platform: '' }, now), 'U-turn went the wrong way');
  const long = 'The sections stayed on all along the headland at the north end, where the boom crosses '
    + 'the passes already sprayed, and only went off at the fence.';
  const t = titleFor({ title: '', description: long, platform: '' }, now);
  assert.equal(t, 'The sections stayed on all along the headland at the north end, where the boom…',
    'the description\'s first words, cut at a whole word');
  assert.ok(t.length <= 80, t);
  assert.equal((await post(dump)).status, 201);
  assert.match(github.issues[0].title, /^Bug report from Windows, \d{4}-\d{2}-\d{2} \d{2}:\d{2} UTC$/);
  assert.match(github.issues[0].body, /^\*No description given\.\*/);
});

test('a way to reply is still needed, and the username must be someone', async () => {
  const turnedAway = async meta => {
    const res = await post(dump, { ...META, ...meta });
    assert.equal(res.status, 400);
    return (await res.json()).error;
  };
  assert.match(await turnedAway({ github: '' }), /GitHub username or an email/);
  assert.match(await turnedAway({ github: 'not a name' }), /Not a GitHub username/);
  assert.match(await turnedAway({ github: 'nobody-here' }), /No GitHub user @nobody-here/);
  assert.equal(github.files.length, 0);
  assert.equal(github.issues.length, 0);
});

test('an email in the dump is enough, and it never reaches the public issue', async () => {
  const res = await post(emailDump, { ...META, github: '' });
  assert.equal(res.status, 201);
  assert.doesNotMatch(github.issues[0].body, /grower@example\.com/);
  assert.match(github.issues[0].body, /Sent from Renato's version of the app\.$/);
});

test('the issue counts the attachments but names none of them', async () => {
  assert.equal((await post(attachedDump)).status, 201);
  assert.match(github.issues[0].body, /Attachments: 2 \(in the dump\)/);
  assert.doesNotMatch(github.issues[0].body, /screen shot|field-notes/);
});

// The fixture dump's build is 1.0.0+abc123.
test('only a build of a commit on the fork\'s branch is taken', async () => {
  env.BUILD_BRANCHES = 'implements-extras';
  github.standing = { 'implements-extras': 'behind' };
  assert.equal((await post(dump)).status, 201);
  assert.equal(github.compared[0], 'implements-extras...abc123');
  github.standing = { 'implements-extras': 'diverged' };
  const res = await post(dump);
  assert.equal(res.status, 403);
  assert.match((await res.json()).error, /not one of Renato's published versions/);
  assert.equal(github.files.length, 1);
  assert.equal(github.issues.length, 1);
});

test('anything but an AgOpenWeb dump is turned away and nothing kept', async () => {
  assert.equal((await post(notDump)).status, 400);
  assert.equal((await post(new TextEncoder().encode('hello'))).status, 400);
  assert.equal((await post(dump.subarray(0, dump.length - 30))).status, 400);
  assert.equal(github.files.length, 0);
  assert.equal(github.issues.length, 0);
});

test('caps: per connection per day, for everyone per day, and a minute\'s rate', async () => {
  env.PER_IP_DAILY = '2';
  assert.equal((await post(another(dump, 1))).status, 201);
  assert.equal((await post(another(dump, 2))).status, 201);
  assert.equal((await post(another(dump, 3))).status, 429);
  assert.equal((await post(another(dump, 3), META, '198.51.100.7')).status, 201, 'another connection still goes');
  env.PER_IP_DAILY = '10'; env.DAILY_CAP = '3';
  assert.equal((await post(another(dump, 4), META, '198.51.100.8')).status, 429);
  assert.equal((await post(another(dump, 1), META, '198.51.100.8')).status, 201, 'a report already made is answered, full or not');
  env.DAILY_CAP = '30';
  env.RATE_LIMIT = { limit: async () => ({ success: false }) };
  assert.equal((await post(another(dump, 5))).status, 429);
  assert.equal(github.files.length, 3);
  assert.equal(github.issues.length, 3);
});

test('GitHub down: 503, so the app sends it again later', async () => {
  github.up = false;
  const res = await post(dump);
  assert.equal(res.status, 503);
  assert.match((await res.json()).error, /sent again by itself later/);
  assert.equal(github.files.length, 0);
});

// Sourcery on fork #510: a dump taken back once its issue may be made left the issue with a dead link,
// and a send again made a second issue.
test('the same zip sent again is the same report: one dump, one issue', async () => {
  const first = await post(dump);
  assert.equal(first.status, 201);
  const again = await post(dump, META, '198.51.100.9');
  assert.equal(again.status, 201);
  assert.deepEqual(await again.json(), { issue: 600, url: 'https://github.com/renato/fork/issues/600' });
  assert.equal(github.files.length, 1);
  assert.equal(github.issues.length, 1);
  assert.equal(github.issueLists, 0, 'the dump\'s label names its issue: GitHub is not asked again');
});

test('an issue not made: the dump stays up, and the send again makes the issue with it', async () => {
  github.issuesUp = false;
  assert.equal((await post(dump)).status, 503);
  assert.equal(github.files.length, 1, 'the dump is kept for the send again');
  assert.deepEqual(github.deleted, []);
  github.issuesUp = true;
  const res = await post(dump);
  assert.equal(res.status, 201);
  assert.equal((await res.json()).issue, 600);
  assert.equal(github.files.length, 1, 'not sent up a second time');
  assert.equal(github.issues.length, 1);
  assert.ok(github.issues[0].body.includes(github.files[0].browser_download_url));
  assert.match(github.files[0].label, /^issue #600, from [0-9a-f]{16}, report [0-9a-f]{16}$/);
});

test('an issue made whose answer was lost: the send again finds it, and makes no second one', async () => {
  github.issueAnswerLost = true;
  assert.equal((await post(dump)).status, 503);
  assert.equal(github.issues.length, 1, 'GitHub made it');
  github.issueAnswerLost = false;
  const from = /from ([0-9a-f]+)/.exec(github.files[0].label)[1];
  const res = await post(dump, META, '198.51.100.9');
  assert.equal(res.status, 201);
  assert.deepEqual(await res.json(), { issue: 600, url: 'https://github.com/renato/fork/issues/600' });
  assert.equal(github.issues.length, 1);
  assert.equal(github.files.length, 1);
  assert.deepEqual(github.deleted, [], 'the issue\'s link still opens the dump');
  assert.equal(github.files[0].label.split(', ')[1], 'from ' + from, 'it still counts for the connection that sent it up');
});

test('a meta too long to be a report\'s is turned away before it is read', async () => {
  const res = await post(dump, { ...META, description: 'x'.repeat(MAX_META) });
  assert.equal(res.status, 413);
  assert.equal(github.files.length, 0);
  assert.equal((await post(dump, { ...META, description: 'é'.repeat(20000) })).status, 201, 'the longest description kept');
});

test('zip read in slices: the same entries as zip.js, and the text inflated', async () => {
  for (const bytes of [dump, emailDump, attachedDump]) {
    const file = new Blob([bytes]);
    const entries = await zipEntries(file);
    assert.deepEqual(entries, listEntries(bytes));
  }
  const file = new Blob([dump]);
  const [sys, logs] = await zipEntries(file);
  assert.match(await zipText(file, sys, 64 * 1024), /^App Version: 1\.0\.0\.0\r\n/);
  assert.equal(await zipText(file, logs, 1024), 'log line\n');
  assert.equal(await zipText(file, sys, 100), null, 'over the limit');
  assert.equal(await zipEntries(new Blob([notDump.subarray(0, 10)])), null);
});

// Sourcery on fork #510: the size an entry says is the sender's word.
test('an entry that inflates past its limit is given up early, not inflated whole', async () => {
  const text = new Uint8Array(50 * 1024 * 1024).fill(32); // 50 MB of spaces, a few tens of KB deflated
  const data = deflateRawSync(text);
  const entry = { name: 'system_info.txt', method: 8, compressedSize: data.length, size: 100, offset: 0 };
  const head = new Uint8Array(30);
  const h = new DataView(head.buffer);
  h.setUint32(0, 0x04034b50, true);
  h.setUint16(26, entry.name.length, true);
  const file = new Blob([head, new TextEncoder().encode(entry.name), data]);
  const Real = globalThis.DecompressionStream;
  let inflated = 0;
  globalThis.DecompressionStream = class {
    constructor(format) {
      const real = new Real(format);
      this.writable = real.writable;
      this.readable = real.readable.pipeThrough(new TransformStream({
        transform(chunk, out) { inflated += chunk.length; out.enqueue(chunk); },
      }));
    }
  };
  try {
    assert.equal(await zipText(file, entry, 64 * 1024), null);
  } finally { globalThis.DecompressionStream = Real; }
  assert.ok(inflated < 4 * 1024 * 1024, `inflated ${inflated} bytes of 50 MB`);
});

test('health answers, anything else is not found', async () => {
  assert.equal((await worker.fetch(new Request('https://w.example/v1/health'), env)).status, 200);
  assert.equal((await worker.fetch(new Request('https://w.example/v1/dumps/x'), env)).status, 404);
});
