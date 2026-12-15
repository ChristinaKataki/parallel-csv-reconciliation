## Git workflow

- Never commit directly to main.
- Always create a separate branch for changes.
- Always open a pull request.
- Never merge a pull request without my explicit approval.
- Never enable auto-merge.

## Write for a new developer

A developer new to this project should be able to find the entry point and
follow a request or a training run within minutes.

- Use descriptive names and straightforward C#. Expand dense expressions into clear steps.
- Keep the structure small. Add a layer, class or dependency only when you can explain what problem it solves here.
- Comment the purpose of each important step and explain surprising choices. Skip comments that just repeat the code.
- During review, ask whether someone unfamiliar with the project could follow the change without a walkthrough.

## Work one ticket at a time

Use [the backlog](BACKLOG.md). Explain the goal and trade-offs in plain language
before coding. Discuss open design choices with the user. Keep changes small,
test each feature as you build it, and show how to verify the result.
