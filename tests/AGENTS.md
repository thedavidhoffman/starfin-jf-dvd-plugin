# Test design and maintenance

- Treat tests as maintained regression coverage, not disposable development checks.
- Keep test entry points short: they should read as a list of clearly named scenarios.
- Split long methods by behavior or scenario, not arbitrary line counts.
- Use descriptive names that explain the behavior being verified.
- Keep important inputs, event sequences, and assertions visible in each scenario.
- Extract repetitive setup, cleanup, reflection, and transport plumbing into focused fixture helpers.
- Keep helpers private and local when only one test class uses them. Private nested fixture classes are appropriate.
- Share helpers across files only when there is a clear, common responsibility; avoid building a general-purpose test framework.
- Comment on why unusual inputs or sequences matter, especially regression cases, authored DVD behavior, timing assumptions, and concurrency.
- Make assertion failures identify the scenario and relevant input.
- Prefer independent scenarios. Where a sequence intentionally shares state, document the lifecycle and ordering dependency.
- Ensure fixtures clean up temporary state and resources when assertions fail.
- During refactoring, preserve existing assertions, edge cases, and behavior. Do not weaken checks merely to make them pass.
- Run the relevant check project after changes. For structural refactors, compare results before and after and investigate changes in assertion counts.
- Keep one-off benchmarks and visual experiments separate from the automated regression suite.
