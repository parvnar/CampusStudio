.libPaths(c(file.path(getwd(), "CampusStudio", ".rlib2"), .libPaths()))
registration <- system.file("rstudio", "addins.dcf", package = "CampusPreview")
stopifnot(nzchar(registration), file.exists(registration))
addin <- read.dcf(registration)
stopifnot(addin[1, "Name"] == "Workspace Preview",
          addin[1, "Binding"] == "open_workspace_preview",
          addin[1, "Interactive"] == "false")
cat("PASS: installed package exposes Workspace Preview to RStudio Addins\n")
