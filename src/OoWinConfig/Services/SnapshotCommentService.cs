using System.IO;
using System.Text;

namespace OoWinConfig.Services;

public sealed class SnapshotCommentService
{
    public string Read(string snapshotDirectory, string fallback = "")
    {
        var path = Path.Combine(snapshotDirectory, "comment.txt");
        return File.Exists(path) ? File.ReadAllText(path) : fallback;
    }

    public void Save(string snapshotDirectory, string comment)
    {
        if (!Directory.Exists(snapshotDirectory))
        {
            throw new DirectoryNotFoundException("The selected snapshot directory no longer exists.");
        }

        File.WriteAllText(Path.Combine(snapshotDirectory, "comment.txt"), comment, new UTF8Encoding(false));
    }
}
