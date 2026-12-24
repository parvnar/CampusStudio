.libPaths(c(file.path(getwd(), "CampusStudio", ".rlib"), .libPaths()))
Sys.setenv(CAMPUSSTUDIO_DATA_DIR = file.path(getwd(), "CampusStudio", ".testdata"),
           CAMPUSSTUDIO_DEBUG = "1")
source(file.path(getwd(), "CampusStudio", "R", "CampusPreview", "R", "launch.R"))
example_table <- data.frame(a = 1:3)
opened_url <- NULL
options(viewer = function(url) opened_url <<- url)
open_workspace_preview()
stopifnot(startsWith(opened_url, "http://127.0.0.1:5052/open?access="))
cat("PASS: addin cold start\n")
