FileBasket - offline copy tool
==============================

Copy or move files from many folders at once, with filters, in one step.
Portable: FileBasket.exe is a single file. No installer, no registry changes,
no internet access, no updates, no telemetry.

HOW TO USE
 1. Add files/folders (buttons, or drag them from Explorer into the list).
    In "Add folders..." hold Ctrl (or Shift) and click to pick several folders
    at once - this works for both the source list and the destination list.
 2. Optional filters: file name patterns (*.docx;*.pdf), excluded folders,
    size range, modified date range.
 3. Add one or more destination folders - every file is copied into each one.
    Choose Copy or Move, and what to do if a file already exists
    (skip / replace / replace if newer / keep both).
    Move with several destinations deletes the original only after it was
    copied to every destination.
 4. Click Preview to see exactly what will happen, then Start.
 Save job... stores your settings in a .fbjob text file to reuse later.

SCHEDULED / AUTOMATIC RUNS (optional)
 FileBasket.exe /run "C:\path\my job.fbjob"
 Runs without a window and writes "my job.fbjob.log" next to the job file.
 You can add that command to Windows Task Scheduler.

CHECK IT FOR YOURSELF
 - All the code is in FileBasket.cs (one file, readable).
 - Search it for networking code - this should find nothing:
     findstr /i "System.Net Socket Http WebClient Dns Process.Start Registry" FileBasket.cs
 - Rebuild the exe yourself from the source with build.bat
   (uses the C# compiler already included in Windows).

REQUIREMENTS
 Windows 10 or 11 (.NET Framework 4.x is built in).
