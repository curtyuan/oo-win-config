# Context

## Glossary

### SSH Config Tab

A top-level tab dedicated to managing SSH config files. It reads, displays, edits, and writes SSH `Host` blocks. It does not show remote files, software profiles, snapshots, restore actions, or trash.

### SSH Config Source

An SSH config file selected by the user, such as `C:\Users\User\.ssh\config` or `D:\ssh\work.config`. Windows users may have multiple sources, and the selected source is the source of truth for the host cards shown in the SSH Config tab.

### SSH Host Card

A card representation of one SSH `Host` block from the selected SSH Config Source. Editing the card changes that `Host` block and can be written back to the config source.

### Remote Profile Management

The Remote tab workflow for using SSH connections to collect software profile files from remote machines. It picks a `Host` from the selected SSH Config Source but is not part of the SSH Config Tab. Collection from and restore to Linux are implemented; Windows profiles are not.

### Remote Profile

A developer-defined list of files, directories, and read-only commands to collect from one remote OS, stored in `data/remote-profiles/`.
