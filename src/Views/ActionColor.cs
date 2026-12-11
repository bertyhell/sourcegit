namespace SourceGit.Views
{
    /// <summary>
    ///     Semantic color for action icons. Maps to the `Path.action_*` style classes
    ///     and the `Brush.Action.*` theme resources.
    /// </summary>
    public enum ActionColor
    {
        None = 0,
        Delete,
        Merge,
        Fetch,
        Pull,
        Push,
        Create,
    }
}
