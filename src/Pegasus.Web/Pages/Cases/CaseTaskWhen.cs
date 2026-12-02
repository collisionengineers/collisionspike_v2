using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// The New task dialog's When choice: an ordinary task, one for the Case's current stage that
/// takes over its Next action, or one scheduled for a later stage. The dialog posts the kind
/// (<see cref="Ordinary"/>, <see cref="Current"/> or <see cref="Stage"/>), the stage's name for
/// the last (or the two together as <c>stage:{Stage}</c>), and whether the scheduled task takes over the Next action when it opens.
/// </summary>
public static class CaseTaskWhen
{
    public const string Ordinary = "ordinary";
    public const string Current = "current";
    public const string Stage = "stage";

    /// <summary>The stages a task can wait for, each with the words the Case's stage has everywhere else.</summary>
    public static IReadOnlyList<(string Value, string Label)> StageChoices { get; } =
        CaseTaskSchedule.Stages.Select(stage => (stage.ToString(), OperatorLabels.CaseStage(stage))).ToArray();

    /// <summary>The stage and Next action takeover a posted choice means; a choice the dialog cannot post is refused.</summary>
    public static (CaseLifecycleState? Stage, bool TakesOverNextAction) Parse(string? when, string? stage, bool takeOver)
    {
        var choice = string.IsNullOrWhiteSpace(when) ? Ordinary : when.Trim();
        // One select can post the kind and the stage together as "stage:{Stage}".
        if (choice.StartsWith(Stage + ":", StringComparison.Ordinal))
        {
            stage = choice[(Stage.Length + 1)..];
            choice = Stage;
        }

        switch (choice)
        {
            case Ordinary:
                return (null, false);
            case Current:
                return (null, true);
            case Stage:
                if (Enum.TryParse<CaseLifecycleState>(stage, out var parsed)
                    && Enum.IsDefined(parsed)
                    && CaseTaskSchedule.IsSchedulable(parsed))
                {
                    return (parsed, takeOver);
                }

                break;
        }

        throw new ArgumentException("The task's When choice is not one the dialog offers.", nameof(when));
    }
}
