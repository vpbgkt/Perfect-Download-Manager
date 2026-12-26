namespace PDM.Platform;

/// <summary>The folders this user's command line looks for programs in.</summary>
public interface IUserPath
{
    void Add(string folder);
    void Remove(string folder);
}
