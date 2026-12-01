# Settings

Open **Settings** from the bottom of the left navigation rail, or choose **Tools → Options…**. Settings changes how Motif looks. It also holds the keyboard shortcut list, project parsing limits, grammar-check defaults, assistant access, problem reports and version information. **Help → Help Topics** opens guidance for the current page. Display choices are remembered for this user on this computer; a project's parsing limits are saved with that project's [Default Selection](term:default-selection).

Settings opens as a page. **Back** returns to the page you were using; Escape does the same after handling any field edit. The section navigator is the page's side panel and collapses in a narrow window. Select **Settings** again to open it, then choose a section or collapse the side bar to use the page's full width. [The Motif window](guide:the-window) describes how the panels fold away and return.

## Display

Zoom changes the Motif window's layout and text together. At higher zoom the usable page area is smaller, so scroll within a page to reach its content. Display shows the available zoom choices; [Keyboard shortcuts](guide:keyboard-shortcuts) lists their keys.

**Reset to 100%** is always visible and is disabled when zoom is already 100%.

The **Diagnostics** switch shows or hides the optional Diagnostics page and is remembered for this person. It starts off for a new preference store.

Theme can follow the operating system or use Light or Dark. The change applies while Settings is open.

## Parsing

The Parsing group edits the current project's Default Selection. Setup, Settings, and **Analysis options** edit that same saved limit policy; the next parse uses it, while earlier results keep the limits from their own run. See [Default Selection](guide:default-selection) and [first-run setup](guide:first-run-setup) for choosing what to parse.

The window labels the parser work limit **Parser step limit per word**.

Choose Sources and Texts on **Texts**. Settings does not provide a second Source or Text-selection editor.

When the parser work limit is finite, the time limit can follow Motif's estimate or use a value you set. Your value stays in force when the work limit changes, until you choose the estimate again. When the time limit follows the estimate, a parse gives each word ten times the estimated time as a safety net. A slow computer then reaches the parser work limit first. Setup, Settings and the command line all work this way. With no parser work limit there is no time limit, and Motif clears any value you set.

Enter commits a number, and so does leaving the field. A limit must be a positive whole number, and the time must be in range. If Motif refuses a value, it says why beside the field and keeps what you typed. Nothing is saved, and the Selection a run uses stays as it was. Escape, leaving the Parsing group or leaving Settings puts the last saved value back in the field. If the value is fine but Motif cannot save it, for example because someone changed the Selection elsewhere first, Motif restores the saved limits and says why.

## Default Proposal Checks

Default Proposal Checks sets how thorough Motif's grammar check is when it runs by itself or for a Proposal. **Compare Stored Analyses** checks that each word's saved analyses still parse, which is the one part of a grammar check that slows down as a project grows. Choose one:

- **Within a work budget (recommended)** compares words until a fixed amount of work is spent, then says how many were left. The result is the same on every computer.
- **Every word** compares all of them. A large project can take half a minute or more.
- **Off** skips the comparison; the other grammar checks still run.

The choice is remembered for this user on this computer and applies to the next grammar check. Results already shown keep the choice they were checked with. The command line's [Check a grammar](cmd:grammar%20check) accepts `--stored-analyses` to override it for one run.

## AI Handoff

Turn on **Show Hand Off by Copying Files** in **Display** to show the AI Handoff controls in Settings. When you request a Handoff for selected words, Motif opens those controls with the words selected. Choose the write action yourself and read the data-sensitivity notice before you share the files. See [AI Handoff](guide:ai-handoff).

## Keyboard Shortcuts

This section lists every shortcut. Type in the search box to narrow the list. [Keyboard shortcuts](guide:keyboard-shortcuts) shows the same table.

## Assistant Access

**Assistant Access** has one switch, **Let Assistants Use Motif's Tools**. It lets assistants such as Claude Desktop use Motif's tools through the MCP. See [Connect an assistant](guide:ai-assistants).

## Writing Systems

For the project's writing-system settings and how to change them in FieldWorks, see [Writing systems in the window](guide:writing-systems).

## Help and reports

Settings lets you preview a problem report. Read [When something goes wrong](guide:when-something-goes-wrong) for what a report includes and how local details are handled.

## About and data folders

About shows Motif, PanGloss, and operating-system versions and can copy those lines. Its folder button opens the managed data root, which holds Motif's paired project data and parser artifacts; FieldWorks projects remain in their own folders. See [When something goes wrong](guide:when-something-goes-wrong) for report contents and privacy choices.
