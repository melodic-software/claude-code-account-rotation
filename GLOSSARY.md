# Claude Code account rotation glossary

The words of one context: switching Claude accounts on your own machines, and paying for CI with them. Words of the organization's automation, such as lane, are in the [automation glossary](https://github.com/melodic-software/standards/blob/main/standards/process/automation-glossary.md). [Side](https://github.com/melodic-software/dotfiles/blob/main/GLOSSARY.md#side) is defined in the dotfiles glossary, which owns it; this tool switches the Claude Code sign-in of one side at a time. `Avoid:` marks names we rejected: use the entry's name instead. If an entry is wrong about what the program does, the program is right: report it.

## CI role

A named set of GitHub secrets, a Claude token and usually an API key, that a group of CI lanes pays with. An account backs each secret, and the role gives no permissions.

Avoid: funding role

## Leader

The one process on each machine that keeps the parked **token families** (those that no [side](https://github.com/melodic-software/dotfiles/blob/main/GLOSSARY.md#side) is using) and moves them between that machine's sides; a follower runs on another side and holds only that side's live one. The settings choose the leader: there is no election, and a follower never takes over.

## Token family

One independent sign-in of an account: its current access and refresh tokens, and every pair that a token refresh replaces them with. An account can have several, and each is in one place at a time.

Avoid: lineage, session family, session login
