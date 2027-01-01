namespace SidMe.Checks.Harness;

/// <summary>Counts both indexed and sequential accesses to a playlist.</summary>
internal sealed class CountedFiles(string[] files) : IReadOnlyList<string>
{
    public int Visits { get; private set; }
    public int Count => files.Length;
    public string this[int i] { get { Visits++; return files[i]; } }
    public IEnumerator<string> GetEnumerator()
    {
        for (int i = 0; i < Count; i++)
            yield return this[i];
    }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
