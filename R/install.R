args <- commandArgs(trailingOnly = TRUE)
if (length(args) != 1L) stop("Pass the CampusPreview package folder.")
package <- normalizePath(args[[1L]], mustWork = TRUE)
library <- Sys.getenv("R_LIBS_USER")
if (!nzchar(library)) {
  version <- paste(R.version$major, strsplit(R.version$minor, "\\.")[[1L]][[1L]], sep = ".")
  library <- file.path(path.expand("~"), "R", "win-library", version)
}
dir.create(library, recursive = TRUE, showWarnings = FALSE)
install.packages(package, repos = NULL, type = "source", lib = library)
