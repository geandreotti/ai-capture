using System;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace ChromeHypercube.AICapture
{
    public class RunRetentionTests
    {
        private static readonly DateTime Now = DateTime.Now;
        private string _project;

        [SetUp]
        public void SetUp()
        {
            _project = Path.Combine(Path.GetTempPath(), "ai-capture-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_project);
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_project, true);

        [Test]
        public void OldestCapturesLeave_UntilTheRestFitsTheLimit()
        {
            Write("shots/a/oldest.png", 600, 5);
            Write("shots/b/old.mp4", 600, 3);
            Write("shots/b/newer.JPG", 600, 2);

            var report = Clean(true, "shots");

            Assert.AreEqual(new[] { "shots/b/newer.JPG" }, Files());
            Assert.AreEqual(2, report.files);
            Assert.AreEqual(600 / 1024f, report.keptMegabytes, 0.01f);
            Assert.IsFalse(Directory.Exists(Full("shots/a")), "a folder left empty goes too");
        }

        [Test]
        public void WhatWasCapturedToday_Stays_WhateverItWeighs()
        {
            Write("shots/today.png", 1500, 0.5);
            Write("shots/yesterday.png", 10, 1.5);

            Clean(true, "shots");

            Assert.AreEqual(new[] { "shots/today.png" }, Files());
        }

        [Test]
        public void OtherFiles_AndFoldersWithTheKeepMarker_AreNeverTouched()
        {
            Write("shots/backup.zip", 1500, 20);
            Write("shots/approved/.keep", 0, 20);
            Write("shots/approved/deep/target.png", 1500, 20);
            Write("shots/new.png", 1100, 2);

            Clean(true, "shots");

            Assert.AreEqual(new[] { "shots/approved/.keep", "shots/approved/deep/target.png", "shots/backup.zip" }, Files());
        }

        [Test]
        public void WithoutApply_NothingIsDeleted_AndTheReportSaysWhatWould()
        {
            Write("shots/film/a.png", 900, 4);
            Write("shots/film/b.png", 900, 3);
            Write("shots/c.png", 900, 2);

            var report = Clean(false, "shots", "shots/film"); // listed twice: counted once

            Assert.AreEqual(3, Files().Length);
            Assert.AreEqual(2, report.files);
            Assert.IsFalse(report.applied);
        }

        [TestCase("")]
        [TestCase(".")]
        [TestCase("..")]
        [TestCase("../other_project/shots")]
        [TestCase("C:/Windows")]
        [TestCase("Assets")]
        [TestCase("assets/Art")]
        [TestCase("shots/../Assets")]
        [TestCase("AICaptureGoldens/menu")]
        [TestCase(".git")]
        public void FoldersThatAreNotCaptures_AreRefused(string folder)
        {
            Assert.IsNull(RunRetention.CaptureFolder(_project, folder));
            Assert.AreEqual(1, Clean(true, folder).problems.Count, "and the person is told");
        }

        [Test]
        public void NameThatIsNotAPath_DoesNotStopTheCleanup()
        {
            Write("shots/old.png", 1100, 2);

            Clean(true, "a|b\"<>:c", "shots");

            Assert.IsEmpty(Files());
        }

        [Test]
        public void RunWaitingForApproval_AndTheLastRun_AreNotLostToTheWeight()
        {
            Write("menu/20261220_100000_pt/home.png", 900, 6);
            Write("menu/20261220_100000_pt/regression_report.json", 1, 6);
            File.WriteAllText(Full("menu/20261220_100000_pt/regression_report.json"), "{ \"status\": \"needs_approval\" }");
            Write("menu/20261221_100000_pt/home.png", 900, 5);
            Write("film/20261222_100000/0001.png", 900, 4);
            Write("film/20261222_100000/0002.png", 900, 4);

            RunRetention.KeepUnder(1, new[] { _project }, Now, new CleanupReport { applied = true }, Full("menu/20261221_100000_pt"));

            Assert.AreEqual(3, Files().Count(f => f.EndsWith(".png")));
            Assert.AreEqual(1, Files().Count(f => f.StartsWith("film/")), "only the film pays for the weight");
        }

        [Test]
        public void TempFolder_KeepsTheThreeNewestRuns_AndDropsOldExtras()
        {
            string Run(int daysAgo) => Now.AddDays(-daysAgo).ToString("yyyyMMdd_HHmmss") + "_pt";
            foreach (int days in new[] { 1, 2, 3, 4 }) Write($"menu/{Run(days)}/home.png", 1, days);
            Write("menu/film_old/frame.png", 1, 8);
            Write("menu/film_new/frame.png", 1, 1);
            Write("loose_old/a.png", 1, 8);
            Write("latest.txt", 1, 30);

            RunRetention.Prune(_project, null);

            var expected = new[] { "latest.txt", "menu/film_new/frame.png", $"menu/{Run(1)}/home.png", $"menu/{Run(2)}/home.png", $"menu/{Run(3)}/home.png" };
            CollectionAssert.AreEquivalent(expected, Files());
        }

        private CleanupReport Clean(bool apply, params string[] folders)
        {
            var report = new CleanupReport { applied = apply };
            RunRetention.KeepUnder(1, RunRetention.ProjectFolders(_project, folders, report), Now, report);
            return report;
        }

        private string Full(string path) => Path.Combine(_project, path);

        private string[] Files() => Directory.GetFiles(_project, "*", SearchOption.AllDirectories)
            .Select(f => f.Substring(_project.Length + 1).Replace('\\', '/')).OrderBy(f => f, StringComparer.Ordinal).ToArray();

        private void Write(string path, int kilobytes, double daysOld)
        {
            string full = Full(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllBytes(full, new byte[kilobytes * 1024]);
            File.SetLastWriteTime(full, Now.AddDays(-daysOld));
            Directory.SetLastWriteTime(Path.GetDirectoryName(full), Now.AddDays(-daysOld));
        }
    }
}
