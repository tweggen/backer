using FluentAssertions;
using WorkerRClone.Services;
using Xunit;

namespace WorkerRClone.Tests.Services;

/// <summary>
/// Which drives of /etc/fstab a job misses (BAK-130). The lines are those of real systems.
/// </summary>
public class MountPointsTests
{
    private const string Fstab = """
        # <file system> <mount point>   <type>  <options>       <dump>  <pass>
        UUID=1 / ext4 errors=remount-ro 0 1
        UUID=2  /boot/efi       vfat    umask=0077      0       1
        /swapfile none swap sw 0 0
        UUID=3 none swap sw 0 0
        #UUID=4 /mnt/commented ext4 defaults 0 2
        UUID=5 /mnt/data ext4 defaults,nofail 0 2
        UUID=6 /mnt/usb/ ext4 noauto,user 0 0
        UUID=7 /mnt/my\040disk ext4 defaults 0 2
        /srv/files /export/files none bind 0 0
        nas:/share /mnt/nas nfs x-systemd.automount 0 0
        /dev/sr0 /media/cdrom0 udf,iso9660 user,noauto 0 0
        broken
        """;

    private const string Root = """
        35 2 8:2 / / rw,relatime shared:1 - ext4 /dev/sda2 rw,errors=remount-ro
        36 35 8:1 / /boot/efi rw,relatime shared:34 - vfat /dev/sda1 rw
        """;

    private const string AutomountWaits = "\n50 35 0:45 / /mnt/nas rw,relatime shared:9 - autofs systemd-1 rw,fd=57";


    [Theory]
    // In a drive, and exactly at it.
    [InlineData("/mnt/data/photos", false, "/mnt/data")]
    [InlineData("/mnt/data/photos", true, "/mnt/data")]
    [InlineData("/mnt/data", false, "/mnt/data")]
    [InlineData("/mnt/data", true, "/mnt/data")]
    // Not mounted by itself, with a slash at the end, with a space, from another folder.
    [InlineData("/mnt/usb/x", true, "/mnt/usb")]
    [InlineData("/mnt/my disk/x", true, "/mnt/my disk")]
    [InlineData("/export/files/x", false, "/export/files")]
    // Beside it.
    [InlineData("/mnt/data2", true, "")]
    [InlineData("/mnt/my", true, "")]
    [InlineData("/mnt/commented/x", true, "")]
    [InlineData("/home/me", true, "")]
    // A source misses the files of the drives below it, a destination does not need them.
    [InlineData("/mnt", true, "/mnt/data,/mnt/usb,/mnt/my disk,/mnt/nas")]
    [InlineData("/export", true, "/export/files")]
    [InlineData("/mnt", false, "")]
    [InlineData("/", false, "")]
    // Nobody needs a CD for a backup.
    [InlineData("/media", true, "")]
    public void FindMissing_OnlyNamesTheDrivesThatTheFolderNeeds(string folder, bool isSource, string expected)
        => _findMissing(Root, folder, isSource).Should().Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries));


    [Theory]
    [InlineData("/mnt/data", "60 35 8:17 / /mnt/data rw,relatime shared:50 - ext4 /dev/sdb1 rw")]
    // Without optional fields, and with more than one.
    [InlineData("/mnt/usb", "60 35 8:17 / /mnt/usb rw - ext4 /dev/sdb1 rw")]
    [InlineData("/mnt/data", "60 35 8:17 / /mnt/data rw shared:5 master:1 - ext4 /dev/sdb1 rw")]
    [InlineData("/mnt/my disk", @"60 35 8:17 / /mnt/my\040disk rw,relatime shared:50 - ext4 /dev/sdb1 rw")]
    // A bind mount is an entry of its own.
    [InlineData("/export/files", "60 35 8:2 /srv/files /export/files rw,relatime shared:1 - ext4 /dev/sda2 rw")]
    // The drive comes on top of the automount.
    [InlineData("/mnt/nas", "50 35 0:45 / /mnt/nas rw - autofs systemd-1 rw\n61 50 0:46 / /mnt/nas rw - nfs4 nas:/share rw")]
    public void FindMissing_KnowsWhatIsMounted(string folder, string mountinfo)
    {
        _findMissing(Root, folder, true).Should().Equal(folder);
        _findMissing(Root + "\n" + mountinfo, folder, true).Should().BeEmpty();
        _findMissing(Root + "\n" + mountinfo, folder + "/below", false).Should().BeEmpty();
    }


    [Fact]
    public void FindMissing_AnAutomountThatOnlyWaitsIsNotMounted()
        => _findMissing(Root + AutomountWaits, "/mnt/nas/x", true).Should().Equal("/mnt/nas");


    /// <summary>mountinfo has the folders without links, fstab may not.</summary>
    [Fact]
    public void FindMissing_FollowsTheLinksOfFstab()
    {
        string Resolve(string path) => path.Replace("/mnt/data", "/data");
        const string Mounted = "\n60 35 8:17 / /data rw - ext4 /dev/sdb1 rw";

        MountPoints.FindMissing(Fstab, Root, "/data/x", true, Resolve).Should().Equal("/data");
        MountPoints.FindMissing(Fstab, Root + Mounted, "/data/x", true, Resolve).Should().BeEmpty();
    }


    /// <summary>To look at a network drive that does not answer would block us, also for other folders.</summary>
    [Fact]
    public void FindMissing_DoesNotTouchWhatIsMounted()
    {
        var touched = new List<string>();
        MountPoints.FindMissing(Fstab, Root + "\n61 35 0:46 / /mnt/nas rw - nfs4 nas:/share rw", "/home/me", true,
            path => { touched.Add(path); return path; });

        touched.Should().Contain("/mnt/data").And.NotContain("/mnt/nas").And.NotContain("/");
    }


    private static List<string> _findMissing(string mountinfo, string folder, bool isSource)
        => MountPoints.FindMissing(Fstab, mountinfo, folder, isSource, path => path);
}
