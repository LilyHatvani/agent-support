// The CLA check's rules (check.cjs), against a stand-in for GitHub's API. Run: node --test .github/cla/check.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { run, decide, signs, PHRASE } = require('./check.cjs');

const pr = (login, id, association, type = 'User') =>
  ({ number: 7, user: { login, id, type }, author_association: association, head: { sha: 'abc123' } });
const onPull = (n) => `https://github.com/o/r/pull/${n}#issuecomment-1`;
const api = (comments, thePr = pr('anna', 11, 'NONE'), statuses = [], listed = []) => ({
  paginate: async (fn, args) => { listed.push(args); return comments; },
  rest: {
    issues: { listCommentsForRepo: () => {} },
    pulls: { get: async () => ({ data: thePr }) },
    repos: { createCommitStatus: async (s) => statuses.push(s) },
  },
});
const verdict = async (comments, who = pr('anna', 11, 'NONE')) =>
  (await decide({ github: api(comments, who), owner: 'o', repo: 'r', pr: who })).state;

test('the signature is the whole comment, plain or quoted once', () => {
  assert.ok(signs(PHRASE));
  assert.ok(signs(`> ${PHRASE}`));
  assert.ok(signs(`\n  ${PHRASE}  \n`));
  assert.ok(!signs(`> ${PHRASE}\n\nwhat is this?`)); // a quote reply of someone else's signature
  assert.ok(!signs(`Thanks!\n${PHRASE}`));
  assert.ok(!signs('```\n' + PHRASE + '\n```'));
  assert.ok(!signs(`${PHRASE} but not really`));
  assert.ok(!signs(null));
});

test('only the author signing on a pull request clears it', async () => {
  assert.equal(await verdict([]), 'failure');
  assert.equal(await verdict([{ user: { id: 11 }, body: PHRASE, html_url: onPull(3) }]), 'success'); // an earlier pull request
  assert.equal(await verdict([{ user: { id: 12 }, body: PHRASE, html_url: onPull(7) }]), 'failure'); // someone else
  assert.equal(await verdict([{ user: { id: 11 }, body: PHRASE, html_url: 'https://github.com/o/r/issues/2#issuecomment-1' }]), 'failure');
});

test('members, collaborators and bots need no signature; first-time and other contributors do', async () => {
  for (const a of ['OWNER', 'MEMBER', 'COLLABORATOR']) assert.equal(await verdict([], pr('x', 1, a)), 'success');
  for (const a of ['NONE', 'CONTRIBUTOR', 'FIRST_TIME_CONTRIBUTOR', 'FIRST_TIMER', 'MANNEQUIN']) assert.equal(await verdict([], pr('x', 1, a)), 'failure');
  const listed = [];
  const bot = pr('dependabot[bot]', 2, 'NONE', 'Bot');
  assert.equal((await decide({ github: api([], bot, [], listed), owner: 'o', repo: 'r', pr: bot })).state, 'success');
  assert.equal(listed.length, 0);
});

test('a comment event sets the status on the pull request head', async () => {
  const statuses = [];
  await run({
    github: api([{ user: { id: 11 }, body: `> ${PHRASE}`, html_url: onPull(7) }], pr('anna', 11, 'NONE'), statuses),
    core: { info: () => {} },
    context: { repo: { owner: 'o', repo: 'r' }, payload: { issue: { number: 7, pull_request: {} }, repository: { default_branch: 'develop' } } },
  });
  assert.equal(statuses.length, 1);
  assert.deepEqual([statuses[0].sha, statuses[0].context, statuses[0].state], ['abc123', 'cla', 'success']);
  assert.ok(statuses[0].description.length <= 140);
});
