// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Threading.Tasks;

namespace AgOpenWeb.ViewModels;

/// <summary>
/// MainViewModel partial: the field session's steps for the ground left to paint and the job's pace (fork only).
/// All of it is <see cref="Services.Fields.FieldProgressService"/>; the view model only starts it once the field's
/// coverage is loaded and stops it with the autosave.
/// </summary>
public partial class MainViewModel
{
    // Field session steps (MainViewModel.FieldSession.cs): started once coverage is loaded, stopped with the autosave.
    private Task OpenFieldProgress(FieldOpening o)
    {
        _fieldProgress.Open();
        return Task.CompletedTask;
    }

    private void CloseFieldProgress() => _fieldProgress.Close();
}
