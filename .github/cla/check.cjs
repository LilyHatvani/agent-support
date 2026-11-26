// The CLA check (CONTRIBUTING.md, decision 0004): a pull request is clear to merge once its author has signed the
// contributor licence agreement, by posting the sign phrase as a comment on this or any earlier pull request here.
// The owner and anyone GitHub already lists as a member or collaborator don't sign. The answer is a commit status
// named "cla" on the pull request's head commit, which branch protection can require.
//
// It runs from the base branch (cla.yml), never from the pull request's own code, and only reads comments: a comment
// is compared with the phrase, never run or put into a command.

const PHRASE = 'I have read the CLA Document and I hereby sign the CLA';
const EXEMPT = new Set(['OWNER', 'MEMBER', 'COLLABORATOR']);

/**
 * Whether a comment is the signature: the whole comment is the phrase, plain or as one quote (> …, as CONTRIBUTING.md
 * shows it). A quote reply of someone else's signature with words of its own, or the phrase inside other text, is not.
 */
function signs(body) {
  const text = String(body ?? '').trim();
  return text === PHRASE || text.replace(/^>\s?/, '').trim() === PHRASE;
}

/** The status for one pull request: { state, description }. */
async function decide({ github, owner, repo, pr }) {
  if (pr.user.type === 'Bot' || EXEMPT.has(pr.author_association)) {
    return { state: 'success', description: 'No CLA needed: a member of the project.' };
  }
  const comments = await github.paginate(github.rest.issues.listCommentsForRepo, { owner, repo, per_page: 100 });
  // A comment on a pull request (an issue's comment doesn't count), by this author (by id, so a renamed login still counts).
  const signed = comments.some((c) => c.user && c.user.id === pr.user.id && /\/pull\/\d+/.test(c.html_url ?? '') && signs(c.body));
  return signed
    ? { state: 'success', description: `${pr.user.login} has signed the CLA.` }
    : { state: 'failure', description: `Waiting for ${pr.user.login} to sign the CLA: comment the phrase in CONTRIBUTING.md.` };
}

/** Entry point for actions/github-script: sets the "cla" status on the pull request's head commit. */
async function run({ github, context, core }) {
  const { owner, repo } = context.repo;
  const number = context.payload.pull_request ? context.payload.pull_request.number : context.payload.issue.number;
  const pr = (await github.rest.pulls.get({ owner, repo, pull_number: number })).data;
  const { state, description } = await decide({ github, owner, repo, pr });
  await github.rest.repos.createCommitStatus({
    owner, repo, sha: pr.head.sha, state, context: 'cla',
    description: description.slice(0, 140),
    target_url: `https://github.com/${owner}/${repo}/blob/${context.payload.repository.default_branch}/CONTRIBUTING.md`,
  });
  core.info(`#${number} (${pr.user.login}): ${state}, ${description}`);
}

module.exports = { run, decide, signs, PHRASE };
